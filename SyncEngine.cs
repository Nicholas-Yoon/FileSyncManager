using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

internal sealed record StorageItem(string Name, bool IsDirectory, long Size = 0,
    DateTime? ModifiedUtc = null, bool IsReparsePoint = false);

internal abstract class StorageFolder : IDisposable
{
    public abstract StorageItem[] List(string relative);
    public abstract Stream OpenRead(string relative);
    public abstract StorageItem? GetFile(string relative);
    public abstract void CreateDirectory(string relative);
    public abstract void Write(string relative, Stream source, long size, DateTime? modifiedUtc,
        bool overwrite, CancellationToken token, Action<string> note);
    public virtual void Dispose() { }
}

internal sealed class LocalFolder : StorageFolder
{
    private readonly string root;

    public LocalFolder(string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Choose an existing folder: {root}");
        Safe(root);
    }

    public static bool Inside(string path, string parent)
    {
        string prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        return path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static void Safe(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Reparse point: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private string Resolve(string relative)
    {
        string path = Path.Combine(root, relative);
        Safe(path);
        return path;
    }

    public override StorageItem[] List(string relative)
    {
        return new DirectoryInfo(Resolve(relative)).EnumerateFileSystemInfos().Select(info =>
        {
            FileAttributes attributes = info.Attributes;
            bool directory = (attributes & FileAttributes.Directory) != 0;
            bool reparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;
            return new StorageItem(info.Name, directory,
                directory || reparsePoint ? 0 : ((FileInfo)info).Length,
                directory || reparsePoint ? null : info.LastWriteTimeUtc, reparsePoint);
        }).ToArray();
    }

    public override Stream OpenRead(string relative) => File.OpenRead(Resolve(relative));

    public override StorageItem? GetFile(string relative)
    {
        var file = new FileInfo(Resolve(relative));
        return file.Exists ? new StorageItem(file.Name, false, file.Length, file.LastWriteTimeUtc) : null;
    }

    public override void CreateDirectory(string relative) => Directory.CreateDirectory(Resolve(relative));

    public override void Write(string relative, Stream source, long size, DateTime? modifiedUtc,
        bool overwrite, CancellationToken token, Action<string> note)
    {
        string destination = Resolve(relative);
        string temp = Path.Combine(Path.GetDirectoryName(destination)!, $".filesync-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                SyncEngine.Transfer(source, output, size, token);
            }
            if (modifiedUtc.HasValue)
                File.SetLastWriteTimeUtc(temp, modifiedUtc.Value);
            token.ThrowIfCancellationRequested();
            Safe(destination);
            File.Move(temp, destination, overwrite);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException e) { note($"Could not remove {temp}: {e.Message}"); }
            catch (UnauthorizedAccessException e) { note($"Could not remove {temp}: {e.Message}"); }
        }
    }
}

internal sealed class Entry
{
    public bool Selected { get; set; }
    public string Path { get; init; } = "";
    public string Status { get; init; } = "";
    public long? Size => Source.IsDirectory ? null : Source.Size;
    public DateTime? Modified => Source.ModifiedUtc?.ToLocalTime();
    internal required StorageItem Source { get; init; }
    internal StorageItem? Target { get; init; }
    internal string SourcePath { get; init; } = "";
}

internal static class SyncEngine
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        long hours = (long)elapsed.TotalHours;
        if (hours > 0) return $"{hours}h {elapsed.Minutes:D2}m {elapsed.Seconds:D2}s";
        if (elapsed.Minutes > 0) return $"{elapsed.Minutes}m {elapsed.Seconds:D2}s";
        return $"{elapsed.Seconds}s";
    }

    internal static bool ValidName(string name)
    {
        if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            return false;
        return stem.Length != 4 || !(stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) || !"123456789¹²³".Contains(stem[3]);
    }

    internal static List<Entry> Compare(StorageFolder source, StorageFolder target,
        CancellationToken token, Action<string> note, Action<int, int>? report = null, bool precise = false)
    {
        var result = new List<Entry>();
        var files = new List<(string Path, StorageItem Item, bool Valid)>();
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.TryPop(out string? folder))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var group in source.List(folder).GroupBy(item => item.Name, Names))
                {
                    token.ThrowIfCancellationRequested();
                    var items = group.ToArray();
                    foreach (var item in items)
                    {
                        string path = Path.Combine(folder, item.Name);
                        bool valid = ValidName(item.Name) && items.Length == 1 && !item.IsReparsePoint;
                        if (!valid)
                            note($"{path}: Unsupported, ambiguous or reparse-point source item.");
                        if (!item.IsDirectory)
                            files.Add((path, item, valid));
                        else if (valid)
                            pending.Push(path);
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException && folder.Length != 0)
            {
                note($"{folder}: {e.Message}");
            }
        }

        var listings = new Dictionary<string, ILookup<string, StorageItem>>(Names);
        var directories = new Dictionary<string, string?>(Names) { [""] = "" };
        string? ResolveTarget(string relative)
        {
            if (directories.TryGetValue(relative, out var cached))
                return cached;
            string? parent = ResolveTarget(Path.GetDirectoryName(relative)!);
            if (parent == null)
                return directories[relative] = null;
            var match = Match(target, parent, Path.GetFileName(relative), listings);
            if (match is { IsDirectory: false })
                throw new IOException($"Target contains a file at {relative}.");
            return directories[relative] = match == null ? null : Path.Combine(parent, match.Name);
        }

        int done = 0;
        report?.Invoke(done, files.Count);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!file.Valid)
                    continue;
                string? parent = ResolveTarget(Path.GetDirectoryName(file.Path)!);
                var match = parent == null ? null : Match(target, parent, file.Item.Name, listings);
                if (match is { IsDirectory: true })
                    throw new IOException("Target has a conflicting directory.");
                if (match == null)
                    result.Add(new Entry { Path = file.Path, SourcePath = file.Path,
                        Source = file.Item, Status = "New", Selected = true });
                else if (precise && (file.Item.Size != match.Size ||
                    !Digest(source, file.Path, token).SequenceEqual(Digest(target, Path.Combine(parent!, match.Name), token))))
                    result.Add(new Entry { Path = file.Path, SourcePath = file.Path,
                        Source = file.Item, Target = match, Status = "Changed", Selected = false });
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                note($"{file.Path}: {e.Message}");
            }
            finally
            {
                report?.Invoke(++done, files.Count);
            }
        }
        return result;
    }

    internal static int Copy(StorageFolder source, StorageFolder target, Entry[] chosen,
        CancellationToken token, Action<string> note, Action<int, int, int>? report = null)
    {
        int copied = 0, files = 0, folders = 0, failed = 0;
        var directories = new Dictionary<string, string>(Names) { [""] = "" };
        var listings = new Dictionary<string, ILookup<string, StorageItem>>(Names);
        foreach (Entry entry in chosen)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string requested = entry.Source.IsDirectory ? entry.Path : Path.GetDirectoryName(entry.Path)!;
                string parent = EnsureDirectories(target, requested, directories, listings, token);
                if (!entry.Source.IsDirectory)
                {
                    string name = Path.GetFileName(entry.Path);
                    StorageItem? current = Match(target, parent, name, listings);
                    if (current != entry.Target || (current != null &&
                        target.GetFile(Path.Combine(parent, current.Name)) != current))
                        throw new IOException("Target changed since comparison. Compare again.");
                    using var input = source.OpenRead(entry.SourcePath);
                    target.Write(Path.Combine(parent, current?.Name ?? name), input, entry.Source.Size,
                        entry.Source.ModifiedUtc, current != null, token, note);
                }
                copied++;
                if (entry.Source.IsDirectory) folders++; else files++;
                note($"Copied: {entry.Path}");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed++;
                note($"{entry.Path}: {e.Message}");
            }
            report?.Invoke(files, folders, failed);
        }
        return copied;
    }

    private static StorageItem? Match(StorageFolder target, string parent, string name,
        Dictionary<string, ILookup<string, StorageItem>> listings)
    {
        if (!listings.TryGetValue(parent, out var items))
        {
            items = target.List(parent).ToLookup(item => item.Name, Names);
            listings.Add(parent, items);
        }
        var matches = items[name];
        var first = matches.FirstOrDefault();
        if (matches.Skip(1).Any() || first?.IsReparsePoint == true)
            throw new IOException($"Target has a conflicting item: {name}");
        return first;
    }

    private static string EnsureDirectories(StorageFolder target, string relative,
        Dictionary<string, string> directories, Dictionary<string, ILookup<string, StorageItem>> listings,
        CancellationToken token)
    {
        if (directories.TryGetValue(relative, out string? existing))
            return existing;

        string prefix = "";
        string actual = "";
        foreach (string name in relative.Split(Path.DirectorySeparatorChar))
        {
            token.ThrowIfCancellationRequested();
            prefix = Path.Combine(prefix, name);
            if (directories.TryGetValue(prefix, out existing))
            {
                actual = existing;
                continue;
            }
            StorageItem? current = Match(target, actual, name, listings);
            if (current is { IsDirectory: false })
                throw new IOException($"Target contains a file at {prefix}.");
            actual = Path.Combine(actual, current?.Name ?? name);
            if (current == null)
                target.CreateDirectory(actual);
            directories[prefix] = actual;
        }
        return actual;
    }

    private static byte[] Digest(StorageFolder folder, string path, CancellationToken token)
    {
        using var stream = folder.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
                return hash.GetHashAndReset();
            hash.AppendData(buffer, 0, read);
        }
    }

    internal static void Transfer(Stream input, Stream output, long size, CancellationToken token)
    {
        var buffer = new byte[1024 * 1024];
        long remaining = size;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
            if (read == 0)
                throw new IOException("Source ended before the expected file size. Compare again.");
            output.Write(buffer, 0, read);
            remaining -= read;
        }
        token.ThrowIfCancellationRequested();
        if (input.Read(buffer, 0, 1) != 0)
            throw new IOException("Source grew after comparison. Compare again.");
    }
}
