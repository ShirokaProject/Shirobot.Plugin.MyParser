using System.Text;
using System.Text.RegularExpressions;
using MyParser.Provider.Douyin.Models;

namespace MyParser.Provider.Douyin.Parsing;

internal static partial class DouyinArticleMarkdownParser
{
    public static List<DouyinArticleBlock> Parse(string markdown)
    {
        var blocks = new List<DouyinArticleBlock>();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return blocks;
        }

        var paragraph = new StringBuilder();
        void FlushParagraph()
        {
            if (paragraph.Length == 0)
            {
                return;
            }

            var text = paragraph.ToString().Trim();
            paragraph.Clear();
            if (!string.IsNullOrWhiteSpace(text))
            {
                blocks.Add(new DouyinArticleBlock { Type = DouyinArticleBlockType.Text, Text = text });
            }
        }

        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        normalized = HtmlBreakRegex().Replace(normalized, "\n");
        foreach (var rawLine in normalized.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
                continue;
            }

            var headingMatch = HeadingRegex().Match(line);
            if (headingMatch.Success)
            {
                FlushParagraph();
                blocks.Add(new DouyinArticleBlock
                {
                    Type = DouyinArticleBlockType.Heading,
                    HeadingLevel = Math.Clamp(headingMatch.Groups["hashes"].Length, 1, 6),
                    Text = CleanInlineMarkdown(headingMatch.Groups["text"].Value),
                });
                continue;
            }

            if (line.StartsWith('>'))
            {
                FlushParagraph();
                var quoteText = CleanInlineMarkdown(line.TrimStart('>').Trim());
                if (!string.IsNullOrWhiteSpace(quoteText))
                {
                    blocks.Add(new DouyinArticleBlock
                    {
                        Type = DouyinArticleBlockType.Quote,
                        Text = quoteText,
                    });
                }
                continue;
            }

            var imageMatch = ImageRegex().Match(line);
            if (imageMatch.Success)
            {
                FlushParagraph();
                var url = imageMatch.Groups["url"].Value.Trim();
                var caption = imageMatch.Groups["alt"].Value.Trim();
                if (!string.IsNullOrWhiteSpace(url))
                {
                    blocks.Add(new DouyinArticleBlock
                    {
                        Type = DouyinArticleBlockType.Image,
                        Url = url,
                        Caption = string.IsNullOrWhiteSpace(caption) ? null : caption,
                    });
                }
                continue;
            }

            var cleaned = CleanInlineMarkdown(line);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                if (paragraph.Length > 0)
                {
                    paragraph.AppendLine();
                }
                paragraph.Append(cleaned);
            }
        }

        FlushParagraph();
        return blocks;
    }

    public static string BuildExcerpt(IReadOnlyList<DouyinArticleBlock> blocks, int maxLength = 160)
    {
        var text = string.Join(" ", blocks
            .Where(block => block.Type is DouyinArticleBlockType.Text or DouyinArticleBlockType.Quote && !string.IsNullOrWhiteSpace(block.Text))
            .Select(block => block.Text!.Trim()));
        if (text.Length <= maxLength)
        {
            return text;
        }

        return text[..maxLength].TrimEnd() + "…";
    }

    private static string CleanInlineMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var result = LinkRegex().Replace(text, "$1 ($2)");
        return result.Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("__", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    [GeneratedRegex(@"^(?<hashes>#{1,6})\s+(?<text>.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"<br\s*/?\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"^!\[(?<alt>[^\]]*)\]\((?<url>https?://[^\s)]+)\)$", RegexOptions.IgnoreCase)]
    private static partial Regex ImageRegex();

    [GeneratedRegex(@"\[(?<text>[^\]]+)\]\((?<url>https?://[^\s)]+)\)")]
    private static partial Regex LinkRegex();
}
