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
    List<Entry> differences = SyncEngine.Compare(source, target, false, false, CancellationToken.None, notices.Add);
    Check(differences.Count == 3 && notices.Count == 0, "Expected two file differences and one empty folder.");
    var newer = differences.Single(entry => entry.Path == first);
    Check(newer.Status == "Target newer" && !newer.Selected, "Newer targets must start unchecked.");
    Check(differences.Single(entry => entry.Path == empty).Source.IsDirectory, "Empty folder was not listed.");
    Check(SyncEngine.Copy(source, target, differences.Where(entry => entry.Selected).ToArray(),
        CancellationToken.None, notices.Add) == 2, "Selected items were not copied.");
    Check(File.ReadAllText(Path.Combine(to, second)) == "sibling", "Relative path was not preserved.");
    Check(File.ReadAllText(Path.Combine(to, first)) == "target", "Unchecked item was overwritten.");
    Check(Directory.Exists(Path.Combine(to, empty)), "Nested empty folder was not copied.");
    Check(File.ReadAllText(Path.Combine(to, "keep.txt")) == "keep", "Target-only file was altered.");

    File.SetLastWriteTimeUtc(Path.Combine(to, first), baseline);
    Check(SyncEngine.Compare(source, target, false, false, CancellationToken.None, notices.Add).Count == 0,
        "Fast mode must treat matching size and timestamp as identical.");
    Entry changed = SyncEngine.Compare(source, target, true, false, CancellationToken.None, notices.Add).Single();
    Check(changed.Path == first, "SHA-256 must detect a same-size content difference.");
    Check(SyncEngine.Copy(source, target, new[] { changed }, CancellationToken.None, notices.Add) == 1,
        "Selected replacement was not copied.");
    Check(File.ReadAllText(Path.Combine(to, first)) == "source", "Replacement content is wrong.");
    Check(File.GetLastWriteTimeUtc(Path.Combine(to, first)) == baseline, "Local timestamp changed.");
    Check(SyncEngine.Compare(target, source, true, false, CancellationToken.None, notices.Add)
        .Single().Path == "keep.txt", "Reverse comparison must keep relative paths.");

    File.SetLastWriteTimeUtc(Path.Combine(to, first), baseline.AddSeconds(1));
    Check(SyncEngine.Compare(source, target, false, true, CancellationToken.None, notices.Add).Count == 0,
        "Phone comparison must account for timestamp rounding.");
    Console.WriteLine("Passed recursive comparison, relative paths, empty folders, selection, replacement, SHA-256 and MTP timestamp tolerance.");
}
finally { Directory.Delete(root, recursive: true); }
