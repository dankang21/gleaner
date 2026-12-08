using System.Globalization;
using Gleaner.Core.Decoding;

namespace Gleaner.DemoServer;

/// <summary>
/// A file encoded as article bodies, one per part (CRLF lines, not dot-stuffed). Instances are shared by all
/// <see cref="DemoContent.CreateGroups"/> calls and never modified; articles get private copies of the bodies.
/// </summary>
internal sealed class EncodedFile
{
    private readonly byte[][] _bodies;

    private EncodedFile(string name, long size, uint crc, byte[][] bodies)
    {
        Name = name;
        Size = size;
        Crc = crc;
        _bodies = bodies;
    }

    public string Name { get; }

    /// <summary>Size of the decoded file.</summary>
    public long Size { get; }

    /// <summary>CRC-32 of the decoded file.</summary>
    public uint Crc { get; }

    public int Parts => _bodies.Length;

    /// <summary>A private copy of the body of <paramref name="part"/> (1-based).</summary>
    public byte[] CopyBody(int part) => (byte[])_bodies[part - 1].Clone();

    /// <summary>
    /// yEnc in parts of <paramref name="partSize"/> bytes: a single-part body when everything fits in one part, else
    /// multipart bodies with =ypart ranges and the whole-file crc32 on the last part's =yend line.
    /// </summary>
    public static EncodedFile FromYEnc(string name, byte[] data, int partSize, int lineLength = 128)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfLessThan(partSize, 1);
        int total = Math.Max(1, (int)((data.LongLength + partSize - 1) / partSize));
        uint crc = Crc32.Compute(data);
        var bodies = new byte[total][];
        void EncodePart(int index)
        {
            long offset = (long)index * partSize;
            int length = (int)Math.Min(partSize, data.LongLength - offset);
            bodies[index] = YEnc.Encode(data.AsSpan((int)offset, length), name, data.LongLength, index + 1, total, offset,
                lineLength, total > 1 && index == total - 1 ? crc : null);
        }

        if (total >= 8 && data.Length >= 1 << 20) Parallel.For(0, total, EncodePart);
        else for (int i = 0; i < total; i++) EncodePart(i);
        return new EncodedFile(name, data.LongLength, crc, bodies);
    }

    /// <summary>A UU-encoded single-part body ("begin 644 name" ... "end").</summary>
    public static EncodedFile FromUU(string name, byte[] data) =>
        new(name, data.LongLength, Crc32.Compute(data), [UUEncoding.Encode(data, name)]);
}

/// <summary>
/// Collects the articles of one group with their dates, then numbers them in posting order. Articles added with
/// <c>listed: false</c> take a number but are left out of the group, like articles a server lost or removed.
/// </summary>
internal sealed class DemoGroupBuilder
{
    private readonly List<Entry> _entries;

    public DemoGroupBuilder(int capacity = 64) => _entries = new List<Entry>(capacity);

    public int Count => _entries.Count;

    public DemoArticle Add(string messageId, string subject, string from, DateTime dateUtc, byte[] body, bool listed = true)
    {
        var article = new DemoArticle { MessageId = messageId, Subject = subject, From = from, DateUtc = dateUtc, Body = body };
        _entries.Add(new Entry(article, listed, _entries.Count));
        return article;
    }

    /// <summary>Numbers the articles from 1 by date (ties keep the order of <see cref="Add"/>).</summary>
    public DemoGroup Build(string name, string description)
    {
        _entries.Sort(static (a, b) =>
        {
            int c = a.Article.DateUtc.CompareTo(b.Article.DateUtc);
            return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
        });
        var group = new DemoGroup(name, description);
        group.Articles.Capacity = _entries.Count;
        long number = 0;
        foreach (var entry in _entries)
        {
            number++;
            if (!entry.Listed) continue;
            entry.Article.Number = number;
            group.Articles.Add(entry.Article);
        }
        return group;
    }

    private readonly record struct Entry(DemoArticle Article, bool Listed, int Sequence);
}

/// <summary>Subject conventions of binary posts.</summary>
internal static class DemoSubjects
{
    /// <summary>"x" or zero-padded to the width of <paramref name="total"/> ("07" of "12").</summary>
    public static string Counter(int value, int total, bool pad)
    {
        string text = value.ToString(CultureInfo.InvariantCulture);
        if (!pad) return text;
        int width = total.ToString(CultureInfo.InvariantCulture).Length;
        return text.Length >= width ? text : new string('0', width - text.Length) + text;
    }

    /// <summary>'prefix"name" yEnc (p/t)' - the yEnc posting convention; the part counter comes last.</summary>
    public static string Binary(string prefix, string fileName, int part, int total, bool pad = false) =>
        string.Concat(prefix, "\"", fileName, "\" yEnc (", Counter(part, total, pad), "/", total.ToString(CultureInfo.InvariantCulture), ")");
}
