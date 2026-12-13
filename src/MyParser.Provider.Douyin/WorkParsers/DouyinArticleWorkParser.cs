using System.Text.Json;
using MyParser.Provider.Douyin.Abstractions;
using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Parsing;
using static MyParser.Provider.Douyin.Parsing.DouyinParseHelpers;

namespace MyParser.Provider.Douyin.WorkParsers;

public sealed class DouyinArticleWorkParser : IDouyinWorkParser
{
    public bool CanParse(JsonElement aweme) =>
        TryGetProperty(aweme, "article_info", out var article) && article.ValueKind == JsonValueKind.Object
        && (GetLong(aweme, "aweme_type") == 163 || !string.IsNullOrWhiteSpace(GetString(article, "article_id"))
            || TryGetProperty(article, "article_content", out _));

    public DouyinParseResult Parse(JsonElement aweme, string fallbackAwemeId, string sourceUrl)
    {
        var awemeId = GetString(aweme, "aweme_id") ?? fallbackAwemeId;
        var article = aweme.GetProperty("article_info");
        var articleId = GetString(article, "article_id");
        if (awemeId != fallbackAwemeId || (!string.IsNullOrWhiteSpace(articleId) && articleId != fallbackAwemeId))
        {
            throw new DouyinParseException("抖音长图文响应的文章 ID 与请求不一致。");
        }

        string? markdown = null;
        if (TryGetProperty(article, "article_content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Object)
            {
                markdown = GetString(content, "markdown");
            }
            else if (content.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(content.GetString()))
            {
                using var document = JsonDocument.Parse(content.GetString()!);
                markdown = GetString(document.RootElement, "markdown");
            }
        }
        if (string.IsNullOrWhiteSpace(markdown))
        {
            throw new DouyinParseException("抖音长图文 Markdown 正文为空。");
        }

        var blocks = DouyinArticleMarkdownParser.Parse(markdown);
        if (blocks.Count == 0)
        {
            throw new DouyinParseException("抖音长图文正文解析为空。");
        }
        var coverUrl = blocks.FirstOrDefault(block => block.Type == DouyinArticleBlockType.Image)?.Url;
        if (string.IsNullOrWhiteSpace(coverUrl) && TryGetProperty(aweme, "video", out var video))
        {
            coverUrl = ExtractFirstUrl(video, "cover") ?? ExtractFirstUrl(video, "origin_cover");
        }
        TryGetProperty(aweme, "author", out var author);
        TryGetProperty(aweme, "music", out var music);

        return new DouyinParseResult
        {
            AwemeId = awemeId,
            SourceUrl = sourceUrl,
            Title = GetString(article, "article_title") ?? GetString(aweme, "desc") ?? "抖音长图文",
            Description = DouyinArticleMarkdownParser.BuildExcerpt(blocks),
            AuthorName = GetString(author, "nickname"),
            AuthorId = GetString(author, "sec_uid") ?? GetString(author, "uid"),
            AuthorAvatarUrl = ExtractAuthorAvatarUrl(author),
            AuthorFollowerCount = GetLong(author, "follower_count"),
            AuthorRegion = GetString(author, "region") ?? GetString(author, "ip_location"),
            CreateTimeUnixSeconds = GetFirstLong(aweme, "create_time", "createTime"),
            CoverUrl = coverUrl,
            MusicUrl = ExtractFirstUrl(music, "play_url"),
            MusicTitle = GetString(music, "title"),
            MusicAuthor = GetString(music, "author"),
            DurationMilliseconds = GetLong(music, "duration") * 1000,
            LikeCount = GetStatisticLong(aweme, "digg_count", "diggCount"),
            CommentCount = GetStatisticLong(aweme, "comment_count", "commentCount"),
            CollectCount = GetStatisticLong(aweme, "collect_count", "collectCount"),
            ShareCount = GetStatisticLong(aweme, "share_count", "shareCount"),
            Tags = ExtractTags(aweme),
            ArticleBlocks = blocks,
        };
    }
}
