using System.Text.RegularExpressions;

namespace MyParser.Provider.Douyin.Parsing;

internal static partial class DouyinShareCommandExtractor
{
    public static bool ContainsShareCommand(string? text) => ExtractShareCommand(text) is not null;

    public static string? ExtractShareCommand(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var commands = new HashSet<string>(StringComparer.Ordinal);
        foreach (var regex in new[]
                 {
                     DouyinMarkRegex(),
                     ArticleMarkRegex(),
                     CaretMarkRegex(),
                     MixedCaretMarkRegex(),
                 })
        {
            foreach (Match match in regex.Matches(text))
            {
                if (match.Groups["start"].Length == match.Groups["end"].Length)
                {
                    commands.Add(match.Value);
                }
            }
        }

        return commands.Count == 1 ? commands.First() : null;
    }

    public static string? TryExtractArticleItemId(string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema) || !Uri.TryCreate(schema, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, "aweme", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "article", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.AbsolutePath, "/detail", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2
                && string.Equals(Uri.UnescapeDataString(pair[0]), "item_id", StringComparison.OrdinalIgnoreCase))
            {
                var itemId = Uri.UnescapeDataString(pair[1]);
                return PositiveIdRegex().IsMatch(itemId) ? itemId : null;
            }
        }

        return null;
    }

    [GeneratedRegex(@"(?<!※)(?<start>※{1,2})(?<code>[A-Za-z0-9]+)(?<end>Š{1,2})(?!Š)")]
    private static partial Regex DouyinMarkRegex();

    [GeneratedRegex(@"(?<!︽)(?<start>︽{1,2})(?<code>[A-Za-z0-9]+)(?<end>※{1,2})(?!※)")]
    private static partial Regex ArticleMarkRegex();

    [GeneratedRegex(@"(?<!ǚ)(?<start>ǚ{1,2})(?<code>[A-Za-z0-9]+)(?<end>\^{1,2})(?!\^)")]
    private static partial Regex CaretMarkRegex();

    [GeneratedRegex(@"(?<!※)(?<start>※{1,2})(?<code>[A-Za-z0-9]+)(?<end>\^{1,2})(?!\^)")]
    private static partial Regex MixedCaretMarkRegex();

    [GeneratedRegex(@"^[1-9]\d*$")]
    private static partial Regex PositiveIdRegex();
}
