namespace Gleaner.Core.Model;

/// <summary>One entry of a server's group list (LIST ACTIVE), optionally with a description (LIST NEWSGROUPS).</summary>
public sealed class NewsGroupInfo
{
    public NewsGroupInfo() { }

    public NewsGroupInfo(string name, long low, long high, char status = 'y')
    {
        Name = name;
        Low = low;
        High = high;
        Status = status;
    }

    public string Name { get; set; } = "";
    public long Low { get; set; }
    public long High { get; set; }

    /// <summary>LIST ACTIVE status: 'y' posting allowed, 'n' no posting, 'm' moderated, etc.</summary>
    public char Status { get; set; } = 'y';

    public string? Description { get; set; }

    /// <summary>Estimated article count from the watermarks.</summary>
    public long EstimatedCount => High >= Low && High > 0 ? High - Low + 1 : 0;

    public override string ToString() => $"{Name} {Low}-{High}";
}
