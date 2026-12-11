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
        bool precise, bool phoneInvolved, CancellationToken token, Action<string> note)
    {
        var result = new List<Entry>();
        var pending = new Stack<(string Source, string Display, string? Target, StorageItem? Folder)>();
        pending.Push(("", "", "", null));
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                StorageItem[] children = source.List(folder.Source);
                if (children.Length == 0 && folder.Folder != null && folder.Target == null)
                {
                    result.Add(new Entry
                    {
                        Path = folder.Display, SourcePath = folder.Source, Source = folder.Folder,
                        Status = "New empty folder", Selected = true
                    });
                }
                var targets = (folder.Target == null ? Array.Empty<StorageItem>() : target.List(folder.Target))
                    .ToLookup(item => item.Name, Names);
                foreach (var group in children.GroupBy(item => item.Name, Names))
                {
                    token.ThrowIfCancellationRequested();
                    var item = group.First();
                    string relative = folder.Display.Length == 0 ? item.Name : $"{folder.Display}\\{item.Name}";
                    try
                    {
                        if (!ValidName(item.Name) || group.Skip(1).Any())
                            throw new IOException("Unsupported or ambiguous source name.");
                        if (item.IsReparsePoint)
                            throw new IOException("Source is a reparse point.");
                        var matches = targets[item.Name];
                        StorageItem? match = matches.FirstOrDefault();
                        if (matches.Skip(1).Any() || (match != null &&
                            (match.IsDirectory != item.IsDirectory || match.IsReparsePoint)))
                            throw new IOException("Target has a conflicting item.");
                        relative = Path.Combine(folder.Display, item.Name);
                        string readPath = Path.Combine(folder.Source, item.Name);
                        string? targetPath = match == null ? null : Path.Combine(folder.Target!, match.Name);
                        if (item.IsDirectory)
                        {
                            pending.Push((readPath, relative, targetPath, item));
                            continue;
                        }
                        if (match != null && item.Size == match.Size)
                        {
                            bool same;
                            if (precise)
                                same = Digest(source, readPath, token).SequenceEqual(Digest(target, targetPath!, token));
                            else if (phoneInvolved && (item.ModifiedUtc == null || match.ModifiedUtc == null))
                                same = false;
                            else if (phoneInvolved)
                                same = (item.ModifiedUtc!.Value - match.ModifiedUtc!.Value).Duration() <= TimeSpan.FromSeconds(2);
                            else
                                same = item.ModifiedUtc == match.ModifiedUtc;
                            if (same)
                                continue;
                        }
                        bool newer = item.ModifiedUtc.HasValue && match?.ModifiedUtc > item.ModifiedUtc;
                        result.Add(new Entry
                        {
                            Path = relative, SourcePath = readPath, Source = item, Target = match,
                            Status = match == null ? "New" : newer ? "Target newer" : "Changed",
                            Selected = !newer
                        });
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        note($"{relative}: {e.Message}");
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException && folder.Folder != null)
            {
                note($"{folder.Display}: {e.Message}");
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
