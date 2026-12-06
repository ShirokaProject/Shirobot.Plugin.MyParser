// Share-code rules adapted from nonebot-plugin-parser-lite, commit
// f4ceac57d528b36f8fcd418213f3b180f9833af2:
// https://github.com/sokoko-org/nonebot-plugin-parser-lite
//
// MIT License
// Copyright (c) 2026 molanp
// Copyright (c) 2024-2026 Les Freire
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System.Text.RegularExpressions;

namespace MyParser.Provider.Douyin.Parsing;

internal static partial class DouyinShareCommandExtractor
{
    // Preserve the upstream character-class semantics, including the literal '|'.
    private const string MixedMarkers = "ωω|ÊÊ|ΨΨ|ΘΘ|ππ|ㄍㄍ|ΦΦ|ÑÑ|ŠŠ|▽▽|ÄÄ|ΔΔ|￠￠|ηη|Э|Ю|Я|д|ё|ζ|ξ|ǐ|爱|哈|喽|嗨|嗯|好|么|哒|吗|我|︽︽|∏∏|※※|➝➝|ǚǚ|бб|жж|ˇˇ|êê|йй|¥¥|^^";
    private const string SegmentedMarker = "(?:€|З|Л|Ж|€€|ЗЗ|ЛЛ|ЖЖ|Ⓐ|Ⓑ|Ⓒ|Ⓓ|Ⓔ|Ⓕ|Ⓖ|Ⓗ|Ⓘ|Ⓙ|Ⓚ|Ⓛ|Ⓜ|Ⓝ|Ⓞ|Ⓟ|Ⓠ|Ⓡ|Ⓢ|Ⓣ|Ⓤ|Ⓥ|Ⓦ|Ⓧ|Ⓨ|Ⓩ|ⓐ|ⓑ|ⓒ|ⓓ|ⓔ|ⓕ|ⓖ|ⓗ|ⓘ|ⓙ|ⓚ|ⓛ|ⓜ|ⓝ|ⓞ|ⓟ|ⓠ|ⓡ|ⓢ|ⓣ|ⓤ|ⓥ|ⓦ|ⓧ|ⓨ|ⓩ|¿|¶|†|‡|←|♠|♣|♥|↑|◊|↔|∞|≠|∫|→|▣|▤|▥|▦|▩|▧|▨|◘|◙|◈|◐|◑|◎|⊙|ﻬ|ஐ|▶|ண|ゅ|ღ|๑|۩|۞|❈|✲|➹|◕|✿|☽|☾|❥|♡|★|♧|➳|➴|➵|❁|ஓ|☜|☞|✡|♦|◘|◙|▣|♟|■|▓|∏|☃|☇|☈|☊|☋|☍|☑|☒|✉|✎|✐|✰|❦|❧|➽|♝|➳|➴|♈|₪|௫|✪|✣|✤|✥|✦|✧|〆|〾)";

    private static readonly Regex[] ShareCodePatterns =
    [
        Compile(@"%%(?<code>[0-9a-zA-Z]{11})%%"),
        Compile(@"ππ(?<code>[0-9a-zA-Z]{11})ππ"),
        Compile("[" + MixedMarkers + @"](?<code>[0-9a-zA-Z]{11,16})[" + MixedMarkers + "]"),
        Compile(@"ΞΞ(?<code>[0-9a-zA-Z]{11})ΞΞ"),
        Compile(@"ωω(?<code>[0-9a-zA-Z]{11})ωω"),
        Compile(@"ΔΔ(?<code>[0-9a-zA-Z]{11})ΔΔ"),
        Compile(@"▽▽(?<code>[0-9a-zA-Z]{11})▽▽"),
        Compile(@"\$\$(?<code>[0-9a-zA-Z]{11})\$\$"),
        Compile(@"ΨΨ(?<code>[0-9a-zA-Z]{11})ΨΨ"),
        Compile(@"ÀÀ(?<code>[0-9a-zA-Z]{11})ÀÀ"),
        Compile(@"αα(?<code>[0-9a-zA-Z]{11})αα"),
        Compile(@"%%(?<code>[0-9a-zA-Z]{11,16})%%"),
        Compile(@"(?<code>€[0-9A-Za-z]{4}€[0-9A-Za-z]{7}€)"),
        Compile(@"ΦΦ(?<code>[0-9a-zA-Z]{11})ΦΦ"),
        Compile(@"ÊÊ(?<code>[0-9a-zA-Z]{11})ÊÊ"),
        Compile(@"ㄍㄍ(?<code>[0-9a-zA-Z]{11})ㄍㄍ"),
        Compile(@"##(?<code>[0-9a-zA-Z]{11,16})##"),
        Compile(@"##(?<code>[0-9a-zA-Z]{11})##"),
        Compile(@"ÑÑ(?<code>[0-9a-zA-Z]{11})ÑÑ"),
        Compile(@"฿฿(?<code>[0-9a-zA-Z]{11})฿฿"),
        Compile(@"ΣΣ(?<code>[0-9a-zA-Z]{11})ΣΣ"),
        Compile(@"ÄÄ(?<code>[0-9a-zA-Z]{11})ÄÄ"),
        Compile(@"ŠŠ(?<code>[0-9a-zA-Z]{11})ŠŠ"),
        Compile(@"ββ(?<code>[0-9a-zA-Z]{11})ββ"),
        Compile(@"#(?<code>[0-9a-zA-Z]{11,16})#"),
        Compile(@"￠￠(?<code>[0-9a-zA-Z]{11})￠￠"),
        Compile(@"ΘΘ(?<code>[0-9a-zA-Z]{11})ΘΘ"),
        Compile(@"ηη(?<code>[0-9a-zA-Z]{11})ηη"),
        Compile(@"(?<code>€[0-9A-Za-z]{4}€[0-9A-Za-z]{7}€|"
                + SegmentedMarker + @"(?<first>[0-9A-Za-z]{4})"
                + SegmentedMarker + @"(?<second>[0-9A-Za-z]{7})"
                + SegmentedMarker + @"|activity_[0-9A-Za-z]{11})"),
    ];

    private static Regex Compile(string pattern) =>
        new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool ContainsShareCommand(string? text) => ExtractShareCommand(text) is not null;

    // Keep the matched fragment for provider routing; submit only its core to the carrier API.
    public static string? ExtractShareCommand(string? text) => FindShareCommand(text)?.Command;

    public static string? ExtractShareCode(string? text) => FindShareCommand(text)?.Code;

    private static (string Command, string Code)? FindShareCommand(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var commands = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var regex in ShareCodePatterns)
        {
            foreach (Match match in regex.Matches(text))
            {
                var code = match.Groups["code"].Value;
                if (match.Groups["first"].Success && match.Groups["second"].Success)
                {
                    code = match.Groups["first"].Value + match.Groups["second"].Value;
                }
                else if (code.StartsWith('€') && code.EndsWith('€'))
                    code = code.Replace("€", string.Empty, StringComparison.Ordinal);
                else if (code.StartsWith("activity_", StringComparison.Ordinal))
                    code = code["activity_".Length..];
                commands.TryAdd(code, match.Value);
            }
        }

        if (commands.Count != 1) return null;
        var command = commands.First();
        return (command.Value, command.Key);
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

    public static string? TryExtractWorkId(string? schema)
    {
        if (TryExtractArticleItemId(schema) is { } articleId)
        {
            return articleId;
        }
        if (string.IsNullOrWhiteSpace(schema) || !Uri.TryCreate(schema, UriKind.Absolute, out var uri))
        {
            return null;
        }
        if (uri.Scheme is "http" or "https")
        {
            return DouyinUrlParser.ExtractAwemeId(schema);
        }
        if (string.Equals(uri.Scheme, "aweme", StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "aweme", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith("/detail/", StringComparison.OrdinalIgnoreCase))
        {
            var id = uri.AbsolutePath["/detail/".Length..].TrimEnd('/');
            return PositiveIdRegex().IsMatch(id) ? id : null;
        }
        return null;
    }

    [GeneratedRegex(@"^[1-9][0-9]*$")]
    private static partial Regex PositiveIdRegex();
}
