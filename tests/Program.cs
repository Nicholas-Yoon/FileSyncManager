using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

Check(SyncEngine.FormatElapsed(TimeSpan.Zero) == "0s", "Zero elapsed time.");
Check(SyncEngine.FormatElapsed(TimeSpan.FromSeconds(59)) == "59s", "Seconds format.");
Check(SyncEngine.FormatElapsed(TimeSpan.FromSeconds(60)) == "1m 00s", "Minute boundary.");
Check(SyncEngine.FormatElapsed(TimeSpan.FromSeconds(3599)) == "59m 59s", "Minutes format.");
Check(SyncEngine.FormatElapsed(TimeSpan.FromSeconds(3600)) == "1h 00m 00s", "Hour boundary.");
Check(SyncEngine.FormatElapsed(TimeSpan.FromSeconds(90061)) == "25h 01m 01s", "Long duration.");
string root = Path.Combine(Path.GetTempPath(), $"FileSyncManager-{Guid.NewGuid():N}");
string from = Path.Combine(root, "source");
string to = Path.Combine(root, "target");
string first = Path.Combine("a", "same.txt");
string second = Path.Combine("b", "same.txt");
string empty = Path.Combine("b", "nested", "empty");
var notices = new List<string>();
DateTime baseline = new(2025, 2, 1, 12, 0, 0, DateTimeKind.Utc);
Directory.CreateDirectory(Path.Combine(from, empty));
Directory.CreateDirectory(Path.Combine(from, "a"));
Directory.CreateDirectory(Path.Combine(to, "a"));
try
{
    File.WriteAllText(Path.Combine(from, first), "source");
    File.WriteAllText(Path.Combine(from, second), "sibling");
    File.WriteAllText(Path.Combine(to, first), "target");
    File.WriteAllText(Path.Combine(to, "keep.txt"), "keep");
    File.SetLastWriteTimeUtc(Path.Combine(from, first), baseline);
    File.SetLastWriteTimeUtc(Path.Combine(to, first), baseline.AddMinutes(1));

    using var source = new LocalFolder(from);
    using var target = new LocalFolder(to);
    var progress = new List<(int Done, int Total)>();
    List<Entry> differences = SyncEngine.Compare(source, target, CancellationToken.None, notices.Add,
        (done, total) => progress.Add((done, total)));
    Check(differences.Count == 1 && differences[0].Path == second && notices.Count == 0,
        "Only missing source files should be listed.");
    Check(progress.SequenceEqual(new[] { (0, 2), (1, 2), (2, 2) }), "Incorrect comparison progress.");
    Check(SyncEngine.Copy(source, target, differences.ToArray(), CancellationToken.None, notices.Add) == 1,
        "New file was not copied.");
    Check(File.ReadAllText(Path.Combine(to, second)) == "sibling", "Relative path was not preserved.");
    Check(File.ReadAllText(Path.Combine(to, first)) == "target", "Existing file was overwritten.");
    Check(!Directory.Exists(Path.Combine(to, empty)), "Empty folder should not be copied.");
    Check(File.ReadAllText(Path.Combine(to, "keep.txt")) == "keep", "Target-only file was altered.");
    Check(SyncEngine.Compare(source, target, CancellationToken.None, notices.Add).Count == 0,
        "Existing files must be excluded regardless of content.");
    Check(SyncEngine.Compare(target, source, CancellationToken.None, notices.Add).Single().Path == "keep.txt",
        "Reverse comparison must keep relative paths.");
    progress.Clear();
    File.SetLastWriteTimeUtc(Path.Combine(to, first), baseline);
    var changed = SyncEngine.Compare(source, target, CancellationToken.None, notices.Add,
        (done, total) => progress.Add((done, total)), precise: true).Single();
    Check(changed.Path == first && changed.Status == "Changed" && !changed.Selected,
        "SHA-256 must detect same-size, same-time changes and leave replacements unchecked.");
    Check(progress.SequenceEqual(new[] { (0, 2), (1, 2), (2, 2) }), "Incorrect SHA-256 progress.");
    changed.Selected = true;
    Check(SyncEngine.Copy(source, target, new[] { changed }, CancellationToken.None, notices.Add) == 1,
        "Selected replacement failed.");
    Check(File.ReadAllText(Path.Combine(to, first)) == "source", "Replacement content is wrong.");
    Check(SyncEngine.Compare(source, target, CancellationToken.None, notices.Add, precise: true).Count == 0,
        "Identical content must be excluded.");
    Console.WriteLine("Passed new-file-only and SHA-256 comparison, progress, relative paths and copy.");
}
finally { Directory.Delete(root, recursive: true); }
