using MediaDevices;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

internal sealed record PhoneDevice(string Id, string Name)
{
    public override string ToString() => Name;
}

internal sealed record PhoneDirectory(string Path, string Name)
{
    public override string ToString() => Name;
}

internal sealed class PhoneFolder : StorageFolder
{
    private readonly MediaDevice device;
    private readonly string root;

    private static IEnumerable<MediaDevice> ConnectedDevices() =>
        MediaDeviceManager.Instance.GetDevices() ?? Enumerable.Empty<MediaDevice>();

    internal static PhoneDevice[] Devices()
    {
        return ConnectedDevices().Select(candidate =>
        {
            using (candidate)
                return new PhoneDevice(candidate.DeviceId, candidate.FriendlyName ?? candidate.Description ?? candidate.DeviceId);
        }).ToArray();
    }

    private static MediaDevice Connect(string id, bool writable)
    {
        MediaDevice? selected = null;
        try
        {
            foreach (var candidate in ConnectedDevices())
            {
                if (selected == null && candidate.DeviceId.Equals(id, StringComparison.OrdinalIgnoreCase))
                    selected = candidate;
                else
                    candidate.Dispose();
            }
            if (selected == null)
                throw new IOException("Phone unavailable. Reconnect it, unlock it, and enable USB File transfer (MTP).");

            const MediaDeviceAccess readWrite = MediaDeviceAccess.GenericRead | MediaDeviceAccess.GenericWrite;
            selected.Connect(writable ? readWrite : MediaDeviceAccess.GenericRead);
            return selected;
        }
        catch
        {
            selected?.Dispose();
            throw;
        }
    }

    internal static PhoneDirectory[] Browse(PhoneDevice phone, string? path)
    {
        var connected = Connect(phone.Id, false);
        try
        {
            if (path == null)
            {
                return connected.GetDrives().Where(drive => drive.RootDirectory != null)
                    .Select(drive => new PhoneDirectory(drive.RootDirectory!.FullName,
                        drive.VolumeLabel ?? drive.RootDirectory!.Name)).ToArray();
            }

            return connected.GetDirectoryInfo(path).EnumerateDirectories()
                .Where(directory => SyncEngine.ValidName(directory.Name))
                .Select(directory => new PhoneDirectory(directory.FullName, directory.Name))
                .OrderBy(directory => directory.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        finally { Disconnect(connected); }
    }

    public PhoneFolder(StorageLocation location, bool writable)
    {
        root = location.Path;
        device = Connect(location.DeviceId!, writable);
        try
        {
            if (!device.DirectoryExists(root))
                throw new DirectoryNotFoundException($"Phone folder unavailable: {root}. Browse for it again.");
        }
        catch
        {
            Disconnect(device);
            throw;
        }
    }

    private static void Disconnect(MediaDevice connected)
    {
        using (connected)
            connected.Disconnect();
    }

    public override void Dispose() => Disconnect(device);

    private string Resolve(string relative) => relative.Length == 0 ? root : Path.Combine(root, relative);

    public override StorageItem[] List(string relative)
    {
        return device.GetDirectoryInfo(Resolve(relative)).EnumerateFileSystemInfos().Select(info =>
            info is MediaDirectoryInfo ? new StorageItem(info.Name, true) :
                new StorageItem(info.Name, false, checked((long)info.Length), info.LastWriteTime?.ToUniversalTime()))
            .ToArray();
    }

    public override Stream OpenRead(string relative) => device.GetFileInfo(Resolve(relative)).OpenRead();

    public override StorageItem? GetFile(string relative)
    {
        string path = Resolve(relative);
        if (!device.FileExists(path))
            return null;
        var file = device.GetFileInfo(path);
        return new StorageItem(file.Name, false, checked((long)file.Length), file.LastWriteTime?.ToUniversalTime());
    }

    public override void CreateDirectory(string relative) => device.CreateDirectory(Resolve(relative));

    public override void Write(string relative, Stream source, long size, DateTime? modifiedUtc,
        bool overwrite, CancellationToken token, Action<string> note)
    {
        if (source is not FileStream file || file.Length != size)
            throw new IOException("Expected the original PC file with its scanned size. Compare again.");
        string destination = Resolve(relative);
        token.ThrowIfCancellationRequested();
        if (!overwrite)
        {
            // WPD creates a new object and commits the file data through its stream.
            device.UploadFile(file.Name, destination);
            VerifySize(destination, size);
            return;
        }

        string parent = Path.GetDirectoryName(destination)!;
        string name = Path.GetFileName(destination);
        string suffix = Guid.NewGuid().ToString("N") + Path.GetExtension(name);
        string staged = Path.Combine(parent, "FileSyncManager-upload-" + suffix);
        string backup = Path.Combine(parent, "FileSyncManager-backup-" + suffix);
        bool installed = false;
        try
        {
            device.UploadFile(file.Name, staged);
            VerifySize(staged, size);
            token.ThrowIfCancellationRequested();

            // Keep the old object until its replacement has been installed and checked.
            MovePhoneFile(destination, backup);
            MovePhoneFile(staged, destination);
            VerifySize(destination, size);
            installed = true;
        }
        finally
        {
            if (installed)
                RemoveTemporary(backup, note);
            else
                RestoreBackup(backup, destination, note);
            RemoveTemporary(staged, note);
        }
    }

    private void MovePhoneFile(string from, string to)
    {
        if (device.FileExists(to) || device.DirectoryExists(to))
            throw new IOException($"Phone path already exists: {to}.");

        Exception? error = null;
        try { device.Rename(from, Path.GetFileName(to)); }
        catch (Exception e) { error = e; }
        if (!device.FileExists(to) || device.FileExists(from))
            throw new IOException($"The phone could not rename {from} to {to}.", error);
    }

    private void VerifySize(string path, long expected)
    {
        if (device.GetFileInfo(path).Length != (ulong)expected)
            throw new IOException($"Unexpected size after uploading {path}.");
    }

    private void RestoreBackup(string backup, string destination, Action<string> note)
    {
        try
        {
            if (!device.FileExists(backup))
                return;
            if (!device.FileExists(destination))
                MovePhoneFile(backup, destination);
            if (device.FileExists(backup))
                note($"Original phone file retained at {backup}.");
        }
        catch (Exception e)
        {
            note($"Check for the original phone file at {backup}: {e.Message}");
        }
    }

    private void RemoveTemporary(string path, Action<string> note)
    {
        try
        {
            if (device.FileExists(path))
                device.DeleteFile(path);
        }
        catch (Exception e) { note($"Could not clean up {path}: {e.Message}"); }
    }
}
