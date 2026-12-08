using Gleaner.Core.Filtering;
using Gleaner.Core.Model;
using Gleaner.Util;

namespace Gleaner.Controls;

/// <summary>
/// Background colors of highlighted posts. AppSession applies the filter rules (setting
/// <see cref="PostFlags.Highlighted"/>) but does not expose its <see cref="FilterRuleEngine"/>, so the color of the first
/// matching highlight rule is found again here: one single-rule engine per highlight rule, evaluated on a scalar copy of
/// the post (never on the shared post itself, whose flags belong to the session).
/// </summary>
internal sealed class HighlightColors
{
    private readonly (FilterRuleEngine Engine, Color? Color)[] _rules;

    private HighlightColors((FilterRuleEngine, Color?)[] rules) => _rules = rules;

    /// <summary>Null when every applicable highlight rule uses the default color (no per-post evaluation needed).</summary>
    public static HighlightColors? Create(IEnumerable<FilterRule> rules, string groupName)
    {
        var list = new List<(FilterRuleEngine, Color?)>();
        bool anyColor = false;
        foreach (var rule in rules)
        {
            if (rule is null || !rule.Enabled || rule.Action != FilterAction.Highlight) continue;
            var engine = new FilterRuleEngine([rule.Clone()], groupName);
            if (!engine.HasRules) continue;
            Color? color = string.IsNullOrWhiteSpace(rule.Color) ? null : UiUtil.ParseHtmlColor(rule.Color, StateColors.HighlightBack);
            anyColor |= color is not null;
            list.Add((engine, color));
        }
        return anyColor ? new HighlightColors(list.ToArray()) : null;
    }

    public Color GetBackColor(PostItem post, DateTime nowUtc)
    {
        var probe = CreateProbe(post);
        foreach (var (engine, color) in _rules)
        {
            engine.Apply(probe, nowUtc);
            if (probe.HasFlag(PostFlags.Highlighted)) return color ?? StateColors.HighlightBack;
        }
        return StateColors.HighlightBack;
    }

    /// <summary>
    /// Copy of the fields rules look at. Completeness is reproduced with at most 100 placeholder segments
    /// (CompletePercent is an integer percentage), so the real segment list is never enumerated.
    /// </summary>
    private static PostItem CreateProbe(PostItem post)
    {
        var probe = new PostItem
        {
            Kind = post.Kind,
            Subject = post.Subject ?? "",
            From = post.From ?? "",
            DateUtc = post.DateUtc,
            FileName = post.FileName,
            SetKey = post.SetKey,
            FileIndex = post.FileIndex,
            FileCount = post.FileCount,
            TotalBytes = post.TotalBytes,
            Lines = post.Lines,
        };
        if (post.TotalParts > 0)
        {
            int percent = post.CompletePercent;
            probe.TotalParts = 100;
            for (int i = 0; i < percent; i++) probe.Segments.Add(default);
        }
        return probe;
    }
}
