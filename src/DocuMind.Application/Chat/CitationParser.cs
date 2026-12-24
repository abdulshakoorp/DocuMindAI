using System.Text.RegularExpressions;

namespace DocuMind.Application.Chat;

public sealed record ParsedAnswer(string Text, IReadOnlyList<int> CitedNumbers);

/// <summary>
/// Validates the citation markers in a model's answer. Numbers that do not match a supplied source are removed, so an invented
/// citation can never reach the user. Code is left alone: "items[0]" is not a citation.
/// </summary>
public static partial class CitationParser
{
    public static ParsedAnswer Validate(string answer, int sourceCount)
    {
        var cited = new SortedSet<int>();
        var text = Pattern().Replace(answer, match =>
        {
            if (!match.Groups["numbers"].Success)
            {
                return match.Value;
            }
            var valid = Numbers(match).Where(n => n >= 1 && n <= sourceCount).Distinct().ToList();
            cited.UnionWith(valid);
            return valid.Count == 0 ? "" : match.Groups["space"].Value + string.Concat(valid.Select(n => $"[{n}]"));
        });
        return new ParsedAnswer(text.Trim(), [.. cited]);
    }

    /// <summary>Rewrites each citation number, for example into a link. Return null to leave a number as it is.</summary>
    public static string ReplaceMarkers(string text, Func<int, string?> replace) => Pattern().Replace(text, match =>
        match.Groups["numbers"].Success ? match.Groups["space"].Value + string.Concat(Numbers(match).Select(n => replace(n) ?? $"[{n}]")) : match.Value);

    public static string RemoveMarkers(string text) => Pattern().Replace(text, m => m.Groups["numbers"].Success ? "" : m.Value);

    private static IEnumerable<int> Numbers(Match match) =>
        match.Groups["numbers"].Value.Split(',', StringSplitOptions.TrimEntries).Select(n => int.TryParse(n, out var value) ? value : 0);

    // Fenced code, inline code and links are matched first so that brackets inside them are skipped.
    // "[2](" is the start of a link, not a citation.
    [GeneratedRegex(@"```[\s\S]*?(?:```|$)|`[^`\n]*`|\[[^\]\n]*\]\([^)\n]*\)|(?<space>[ \t]*)\[(?<numbers>\d{1,4}(?:\s*,\s*\d{1,4})*)\](?!\()")]
    private static partial Regex Pattern();
}
