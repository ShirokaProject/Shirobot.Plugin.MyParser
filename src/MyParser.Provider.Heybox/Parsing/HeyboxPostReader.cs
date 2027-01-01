using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyParser.Provider.Heybox.Models;

namespace MyParser.Provider.Heybox.Parsing;

internal static partial class HeyboxPostReader
{
    internal static HeyboxParseResult Read(JsonElement root, string sourceUrl, string linkId)
    {
        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("link", out var link) || link.ValueKind != JsonValueKind.Object)
            throw new HeyboxParseException("小黑盒响应缺少帖子内容。");

        var blocks = new List<HeyboxArticleBlock>();
        var images = new List<string>();
        var livePhotos = new Dictionary<int, string>();
        var videos = new List<string>();
        var isVideo = Flag(link, "has_video");
        if (isVideo)
        {
            AddText(blocks, Plain(Text(link, "text") ?? ""));
            AddMedia(blocks, videos, HeyboxArticleBlockType.Video, Text(link, "video_url"));
            if (videos.Count == 0) throw new HeyboxParseException("小黑盒帖子缺少视频地址。");
        }
        else if (link.TryGetProperty("text", out var body))
        {
            ReadBody(body, blocks, images, videos, livePhotos);
        }
        var plainText = string.Join("\n\n", blocks.Where(block => block.Type == HeyboxArticleBlockType.Text)
            .Select(block => block.Text));
        if (blocks.Count == 0 && images.Count == 0 && videos.Count == 0)
            throw new HeyboxParseException("小黑盒帖子内容为空。");

        var user = link.TryGetProperty("user", out var author) ? author : default;
        var published = Number(link, "create_at");
        var topics = new List<string>();
        if (link.TryGetProperty("topics", out var topicItems) && topicItems.ValueKind == JsonValueKind.Array)
            foreach (var topic in topicItems.EnumerateArray())
                if (Text(topic, "name") is { Length: > 0 } name)
                    topics.Add(name);

        return new HeyboxParseResult
        {
            LinkId = linkId,
            SourceUrl = sourceUrl,
            ResolvedUrl = $"https://www.xiaoheihe.cn/app/bbs/link/{Uri.EscapeDataString(linkId)}",
            Title = Text(link, "title") ?? "小黑盒帖子",
            Description = plainText.Length > 260 ? plainText[..260] + "…" : plainText,
            PlainText = plainText,
            AuthorName = Text(user, "username"),
            AuthorId = Text(user, "userid"),
            AuthorAvatarUrl = MediaUrl(Text(user, "avatar")),
            CoverUrl = isVideo ? MediaUrl(Text(link, "video_thumb")) : images.FirstOrDefault(),
            Blocks = blocks,
            ImageUrls = images,
            LivePhotoUrls = livePhotos,
            VideoUrls = videos,
            ViewCount = Number(link, "click") is { } views && views > 0 ? views : null,
            LikeCount = Number(link, "link_award_num"),
            CommentCount = Number(link, "comment_num"),
            FavoriteCount = Number(link, "favour_count"),
            ShareCount = Number(link, "forward_num"),
            IsArticle = !isVideo && !Flag(link, "use_concept_type"),
            PublishTime = published is > 0 and <= 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds(published.Value).ToLocalTime() : null,
            Topics = topics.Distinct(StringComparer.Ordinal).ToArray(),
            ShareUrl = sourceUrl,
            SourceKind = "api",
        };
    }

    private static void ReadBody(JsonElement body, List<HeyboxArticleBlock> blocks, List<string> images, List<string> videos,
        Dictionary<int, string> livePhotos)
    {
        if (body.ValueKind == JsonValueKind.Array)
        {
            ReadBodyItems(body, blocks, images, videos, livePhotos);
            return;
        }
        if (body.ValueKind != JsonValueKind.String || body.GetString() is not { Length: > 0 } text)
            return;
        if (!text.TrimStart().StartsWith('['))
        {
            ReadHtml(text, blocks, images, videos);
            return;
        }
        using var document = JsonDocument.Parse(text);
        ReadBodyItems(document.RootElement, blocks, images, videos, livePhotos);
    }

    private static void ReadBodyItems(JsonElement body, List<HeyboxArticleBlock> blocks, List<string> images, List<string> videos,
        Dictionary<int, string> livePhotos)
    {
        foreach (var item in body.EnumerateArray())
        {
            switch (Text(item, "type"))
            {
                case "html":
                    ReadHtml(Text(item, "text") ?? "", blocks, images, videos);
                    break;
                case "text":
                    AddText(blocks, Text(item, "text") ?? "");
                    break;
                case "img":
                    if (MediaUrl(Text(item, "url")) is not { } image) break;
                    var caption = Text(item, "desc");
                    var identity = ImageIdentity(OriginalImageUrl(image));
                    var index = images.FindIndex(existing => ImageIdentity(existing) == identity);
                    if (index < 0)
                    {
                        index = images.Count;
                        AddMedia(blocks, images, HeyboxArticleBlockType.Image, image, caption);
                    }
                    else if (!string.IsNullOrWhiteSpace(caption))
                    {
                        var blockIndex = blocks.FindIndex(block => block.Type == HeyboxArticleBlockType.Image
                            && ImageIdentity(block.Url) == identity);
                        if (blockIndex >= 0 && string.IsNullOrWhiteSpace(blocks[blockIndex].Caption))
                            blocks[blockIndex] = blocks[blockIndex] with { Caption = caption };
                    }
                    // 正文 HTML 和 img 可能指向同一张图，实况视频跟随去重后的图片位置。
                    if (MediaUrl(Text(item, "live_url")) is { } liveUrl)
                        livePhotos.TryAdd(index, liveUrl);
                    break;
                case "video":
                    AddMedia(blocks, videos, HeyboxArticleBlockType.Video, Text(item, "url") ?? Text(item, "video_url"));
                    break;
                case "gif":
                    var url = Text(item, "url");
                    var isImage = MediaUrl(url) is { } media && new Uri(media).AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
                    AddMedia(blocks, isImage ? images : videos,
                        isImage ? HeyboxArticleBlockType.Image : HeyboxArticleBlockType.Video, url);
                    break;
            }
        }
    }

    private static void ReadHtml(string html, List<HeyboxArticleBlock> blocks, List<string> images, List<string> videos)
    {
        html = UnsafeHtmlRegex().Replace(html, "");
        var position = 0;
        foreach (Match match in MediaTagRegex().Matches(html))
        {
            ReadTextHtml(html[position..match.Index], blocks);
            var attributes = AttributeRegex().Matches(match.Value).Cast<Match>()
                .GroupBy(attribute => attribute.Groups[1].Value, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => WebUtility.HtmlDecode(group.Last().Groups[3].Value),
                    StringComparer.OrdinalIgnoreCase);
            var image = match.Groups[1].Value.Equals("img", StringComparison.OrdinalIgnoreCase);
            var url = image ? attributes.GetValueOrDefault("data-original")
                              ?? attributes.GetValueOrDefault("data-src") ?? attributes.GetValueOrDefault("src")
                            : attributes.GetValueOrDefault("src");
            AddMedia(blocks, image ? images : videos,
                image ? HeyboxArticleBlockType.Image : HeyboxArticleBlockType.Video, url);
            position = match.Index + match.Length;
        }
        ReadTextHtml(html[position..], blocks);
    }

    private static void ReadTextHtml(string html, List<HeyboxArticleBlock> blocks)
    {
        var position = 0;
        foreach (Match match in TextBlockRegex().Matches(html))
        {
            AddText(blocks, Plain(html[position..match.Index]));
            var tag = match.Groups[1].Value.ToLowerInvariant();
            var text = Plain(match.Groups[3].Value);
            var attributes = match.Groups[2].Value;
            if (attributes.Contains("img-desc", StringComparison.OrdinalIgnoreCase)
                && blocks.LastOrDefault() is { Type: HeyboxArticleBlockType.Image } image)
                blocks[^1] = image with { Caption = text };
            else
                AddText(blocks, text, tag);
            position = match.Index + match.Length;
        }
        AddText(blocks, Plain(html[position..]));
    }

    private static void AddText(List<HeyboxArticleBlock> blocks, string text, string tag = "")
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var level = tag.Length == 2 && tag[0] == 'h' ? tag[1] - '0' : 0;
        blocks.Add(new HeyboxArticleBlock
        {
            Type = HeyboxArticleBlockType.Text,
            Text = text.Trim(),
            TextStyle = level > 0 ? HeyboxArticleTextStyle.Heading
                : tag == "blockquote" ? HeyboxArticleTextStyle.Quote
                : tag == "li" ? HeyboxArticleTextStyle.ListItem : HeyboxArticleTextStyle.Normal,
            HeadingLevel = level,
            IsBold = level > 0,
        });
    }

    private static void AddMedia(List<HeyboxArticleBlock> blocks, List<string> urls,
        HeyboxArticleBlockType type, string? value, string? caption = null)
    {
        if (MediaUrl(value) is not { } url) return;
        if (type == HeyboxArticleBlockType.Image) url = OriginalImageUrl(url);
        AddUrl(urls, url);
        blocks.Add(new HeyboxArticleBlock { Type = type, Url = url, Caption = caption ?? "" });
    }

    private static void AddUrl(List<string> urls, string? value)
    {
        if (MediaUrl(value) is { } url && !urls.Contains(url, StringComparer.Ordinal))
            urls.Add(url);
    }

    private static string? MediaUrl(string? value)
    {
        value = WebUtility.HtmlDecode(value)?.Trim();
        if (value?.StartsWith("//", StringComparison.Ordinal) == true) value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.AbsoluteUri : null;
    }

    private static string? Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString()
                : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null
            : null;

    private static long? Number(JsonElement item, string key) =>
        long.TryParse(Text(item, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static bool Flag(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
        && (value.ValueKind == JsonValueKind.True || Number(item, key) is > 0);

    internal static string OriginalImageUrl(string url) =>
        ThumbnailRegex().Replace(url.Split('?', 2)[0], ".$1");

    private static string ImageIdentity(string url)
    {
        var uri = new Uri(url);
        return uri.Host.EndsWith(".max-c.com", StringComparison.OrdinalIgnoreCase) ? uri.AbsolutePath : url;
    }

    private static string Plain(string html)
    {
        var text = BreakRegex().Replace(html, "\n");
        text = WebUtility.HtmlDecode(TagRegex().Replace(text, ""));
        return BlankLineRegex().Replace(text.Replace("\r", ""), "\n\n").Trim();
    }

    [GeneratedRegex("<(script|style)\\b[^>]*>.*?</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex UnsafeHtmlRegex();
    [GeneratedRegex("<(img|video|source)\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MediaTagRegex();
    [GeneratedRegex("([\\w-]+)\\s*=\\s*(['\"])(.*?)\\2", RegexOptions.Singleline)]
    private static partial Regex AttributeRegex();
    [GeneratedRegex("<(h[1-6]|p|blockquote|li)\\b([^>]*)>(.*?)</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TextBlockRegex();
    [GeneratedRegex("<br\\s*/?>|</(?:p|div|li|h[1-6]|blockquote)\\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();
    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();
    [GeneratedRegex("\\n{3,}")]
    private static partial Regex BlankLineRegex();
    [GeneratedRegex(@"/thumb\.(\w+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ThumbnailRegex();
}
