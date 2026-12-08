using Gleaner.Core.Binaries;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Binaries;

/// <summary>A post set: all files of one release (same poster and SetKey), e.g. the 15 files of "Title [xx/15]".</summary>
internal sealed class PostSet
{
    public string Key { get; init; } = "";
    /// <summary>Readable set name (common subject prefix / title).</summary>
    public string Name { get; set; } = "";
    public string From { get; set; } = "";
    public DateTime DateUtc { get; set; }
    public List<PostItem> Files { get; } = new();
    public long TotalBytes { get; set; }
    /// <summary>Files expected from the [x/y] counter (0 unknown).</summary>
    public int ExpectedFiles { get; set; }
    public int CompleteFiles { get; set; }
    public bool HasPar2 { get; set; }
}

/// <summary>
/// Groups posts into post sets for the tests, which use it to check which posts of the collector and of the demo
/// groups form one set.
/// </summary>
internal static class PostSetBuilder
{
    /// <summary>
    /// Groups binary items by (From, SetKey). Items without a SetKey form singleton sets. Files inside a set are
    /// ordered by FileIndex then FileName. Sets are returned in order of first appearance.
    /// </summary>
    /// <remarks>
    /// Text items (and binaries without a SetKey) become singleton sets, so every item is in exactly one set.
    /// Set keys: "From\nSetKey" for real sets, "\u0001" + GroupingKey for single binaries, "\u0002From\nSubject" for
    /// text items.
    /// </remarks>
    public static List<PostSet> Build(IEnumerable<PostItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var sets = new List<PostSet>();
        var index = new Dictionary<(string From, string SetKey), PostSet>();
        foreach (var item in items)
        {
            if (item is null) continue;
            string from = item.From ?? "";
            if (item.Kind == PostKind.Binary && item.SetKey is not null)
            {
                var key = (from, item.SetKey);
                if (!index.TryGetValue(key, out var set))
                {
                    set = new PostSet { Key = from + "\n" + item.SetKey, From = from };
                    index.Add(key, set);
                    sets.Add(set);
                }
                set.Files.Add(item);
            }
            else
            {
                var set = new PostSet
                {
                    Key = item.Kind == PostKind.Binary && !string.IsNullOrEmpty(item.GroupingKey)
                        ? "\u0001" + item.GroupingKey
                        : "\u0002" + from + "\n" + item.Subject,
                    From = from,
                };
                set.Files.Add(item);
                sets.Add(set);
            }
        }

        foreach (var set in sets) Complete(set);
        return sets;
    }

    private static void Complete(PostSet set)
    {
        var files = set.Files;
        if (files.Count > 1)
        {
            // Stable: equal (FileIndex, FileName) keep their order of appearance.
            var ordered = files
                .OrderBy(f => f.FileIndex)
                .ThenBy(f => f.FileName ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();
            files.Clear();
            files.AddRange(ordered);
        }

        DateTime date = default;
        long bytes = 0;
        int expected = 0, complete = 0;
        bool par2 = false;
        foreach (var f in files)
        {
            if (f.DateUtc != default && (date == default || f.DateUtc < date)) date = f.DateUtc;
            bytes += f.TotalBytes;
            if (f.FileCount > expected) expected = f.FileCount;
            if (f.IsComplete) complete++;
            if (f.FileName is not null && f.FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)) par2 = true;
        }
        set.DateUtc = date;
        set.TotalBytes = bytes;
        set.ExpectedFiles = expected;
        set.CompleteFiles = complete;
        set.HasPar2 = par2;
        set.Name = MakeName(files);
    }

    private static string MakeName(List<PostItem> files)
    {
        if (files.Count == 0) return "";
        var first = files[0];
        if (first.Kind == PostKind.Text) return first.Subject ?? "";

        foreach (var f in files)
        {
            var title = SubjectParser.GetTitle(f.Subject);
            if (title.Length > 0) return title;
        }
        foreach (var f in files)
        {
            var stem = SubjectParser.StripExtensions(f.FileName);
            if (stem.Length > 0) return stem;
        }
        return first.Subject ?? "";
    }
}
