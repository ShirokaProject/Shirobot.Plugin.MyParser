using Shirobot.Plugin.MyParser.Parsing;
using MyParser.Provider.BiliBili.Models;
using MyParser.Provider.BiliBili.Infrastructure;
using MyParser.Provider.BiliBili.Parsing;
using ShiroBot.SDK.Models;

namespace MyParser.Provider.BiliBili.Parsing;

public sealed class BilibiliParseProvider(BilibiliParser parser) : IIncomingMessageParseProvider, IProviderParseTextMatcher, IParseProviderWithParser, IProviderPriority, IProviderCommentPaginator, IDisposable
{
    public BilibiliParser Parser { get; } = parser;
    public object ParserObject => Parser;

    public string Id => "bilibili";
    public string Name => "Bilibili";
    public int Priority => 50;

    public bool CanHandle(string text)
    {
        return BilibiliUrlParser.ClassifyLink(text) == BilibiliLinkKind.Video;
    }

    public string? TryNormalizeParseText(string text, ProviderParseTextContext context)
    {
        if (context.IsUrlLike)
        {
            return BilibiliUrlParser.ExtractStrictBilibiliUrl(text);
        }

        return context.IsAutoParse
            ? BilibiliUrlParser.NormalizeStandaloneBvid(text)
            : BilibiliUrlParser.NormalizeStandaloneVideoId(text);
    }

    public string? ExtractParseText(IncomingMessage message)
    {
        var text = BilibiliLightAppUrlExtractor.ExtractParseText(message);
        return BilibiliUrlParser.ExtractStrictBilibiliUrl(text ?? string.Empty);
    }

    public async Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        var result = await Parser.ParseMediaAsync(text, cancellationToken);
        return result switch
        {
            BilibiliMultiPageParseResult multi => new ParsedMedia
            {
                ProviderId = Id,
                ProviderName = Name,
                MediaId = multi.Bvid,
                SourceUrl = multi.SourceUrl,
                Title = multi.Title,
                AuthorName = multi.AuthorName,
                AuthorId = multi.AuthorId,
                CoverUrl = multi.CoverUrl,
                Description = multi.Description,
                Tags = multi.Tags,
                Kind = ParsedMediaKind.Collection,
                Assets = multi.Pages.Select(page => new MediaAsset
                {
                    Kind = MediaAssetKind.Video,
                    Url = page.SourceUrl,
                    Label = $"P{page.Page} · {page.PartTitle ?? "未命名分 P"}",
                    CacheKey = $"bilibili:{multi.Bvid}:p{page.Page}:cid{page.Cid}",
                }).ToArray(),
                Attributes = new Dictionary<string, string>
                {
                    ["aid"] = multi.Aid.ToString(), ["pages"] = multi.PageCount.ToString(),
                    ["requested_page"] = multi.RequestedPage.ToString(),
                    ["author_avatar_url"] = multi.AuthorAvatarUrl ?? string.Empty,
                    ["publish_timestamp"] = multi.PublishTimestamp.ToString(),
                    ["category"] = multi.CategoryName ?? string.Empty,
                    ["author_location"] = multi.AuthorLocation ?? string.Empty,
                    ["duration_seconds"] = multi.DurationSeconds.ToString(),
                    ["views"] = multi.ViewCount.ToString(), ["likes"] = multi.LikeCount.ToString(),
                    ["coins"] = multi.CoinCount.ToString(), ["favorites"] = multi.FavoriteCount.ToString(),
                    ["shares"] = multi.ShareCount.ToString(),
                },
                Content = [new MediaContentBlock { Kind = MediaContentKind.Text, Text = multi.Description ?? string.Empty }],
            },
            BilibiliParseResult video => new ParsedMedia
            {
                ProviderId = Id,
                ProviderName = Name,
                MediaId = video.Bvid,
                SourceUrl = video.SourceUrl,
                Title = video.Title,
                AuthorName = video.AuthorName,
                AuthorId = video.AuthorId,
                CoverUrl = video.CoverUrl,
                Description = video.Description,
                Tags = video.Tags,
                Kind = ParsedMediaKind.Video,
                Assets = video.VideoStreams.Select(stream => new MediaAsset
                    {
                        Kind = MediaAssetKind.Video, Url = stream.Url, Label = stream.QualityName, BackupUrls = stream.BackupUrls,
                        Referer = video.SourceUrl, CacheKey = $"bilibili:{video.Bvid}:p{video.Page}:cid{video.Cid}",
                        FileNamePrefix = "bilibili",
                        RequestHeaders = CreateMediaHeaders(video.SourceUrl),
                        QualityId = stream.QualityId, Width = stream.Width, Height = stream.Height, FrameRate = stream.Fps, Codec = stream.CodecName,
                    })
                    .Concat(video.AudioStreams.Select(stream => new MediaAsset
                    {
                        Kind = MediaAssetKind.Audio, Url = stream.Url, Label = stream.QualityName, BackupUrls = stream.BackupUrls,
                        Referer = video.SourceUrl, CacheKey = $"bilibili:{video.Bvid}:p{video.Page}:cid{video.Cid}",
                        FileNamePrefix = "bilibili",
                        RequestHeaders = CreateMediaHeaders(video.SourceUrl),
                        QualityId = stream.QualityId, Codec = stream.CodecName,
                    }))
                    .ToArray(),
                Attributes = new Dictionary<string, string>
                {
                    ["author_avatar_url"] = video.AuthorAvatarUrl ?? string.Empty,
                    ["author_pendant_url"] = video.AuthorPendantUrl ?? string.Empty,
                    ["aid"] = video.Aid.ToString(),
                    ["comment_cursor"] = video.CommentNextOffset ?? string.Empty,
                    ["comment_has_more"] = (video.CommentNextOffset is not null || video.OverflowComments.Count > 0).ToString(),
                    ["pages"] = video.PageCount.ToString(), ["requested_page"] = video.Page.ToString(),
                    ["preview_only"] = video.IsPreview ? "true" : "false",
                    ["publish_timestamp"] = video.PublishTimestamp.ToString(),
                    ["category"] = video.CategoryName ?? string.Empty,
                    ["author_location"] = video.AuthorLocation ?? string.Empty,
                    ["duration_seconds"] = video.DurationSeconds.ToString(), ["views"] = video.ViewCount.ToString(),
                    ["likes"] = video.LikeCount.ToString(), ["coins"] = video.CoinCount.ToString(),
                    ["favorites"] = video.FavoriteCount.ToString(), ["shares"] = video.ShareCount.ToString(),
                    ["replies"] = video.ReplyCount.ToString(), ["part_title"] = video.PartTitle ?? string.Empty,
                },
                Content = [new MediaContentBlock { Kind = MediaContentKind.Text, Text = video.Description ?? string.Empty },
                    .. ToCommentBlocks(video.Comments, video.OverflowComments)],
            },
            _ => throw new BilibiliParseException("Bilibili 视频解析返回了未知结果类型。"),
        };
    }

    int IProviderCommentPaginator.GetCommentPageSize(PluginConfig config) => config.BilibiliCommentCount;

    public async Task<CommentPageResult?> FetchCommentsPageAsync(
        ParsedMedia media, string cursor, int count, CancellationToken cancellationToken = default)
    {
        if (media.Kind != ParsedMediaKind.Video
            || !long.TryParse(media.Attributes.GetValueOrDefault("aid"), out var aid) || aid <= 0) return null;

        // The first page has no offset; null also enables pinned comments in the service.
        var offset = string.IsNullOrWhiteSpace(cursor) ? null : cursor;
        var page = await Parser.FetchCommentsPageAsync(media.MediaId, aid, media.AuthorId, count, offset, cancellationToken).ConfigureAwait(false);
        return new(ToCommentBlocks(page.Comments, page.OverflowComments), page.NextOffset,
            page.NextOffset is not null || page.OverflowComments.Count > 0);
    }

    private static MediaContentBlock[] ToCommentBlocks(
        IReadOnlyList<BilibiliCommentInfo> comments, IReadOnlyList<BilibiliCommentInfo> overflow) =>
        [.. comments.Select(comment => ToCommentBlock(comment, "comment")),
         .. overflow.Select(comment => ToCommentBlock(comment, "comment_overflow"))];

    private static MediaContentBlock ToCommentBlock(BilibiliCommentInfo comment, string category) => new()
    {
        Kind = MediaContentKind.Text,
        Text = comment.Message,
        Caption = comment.UserName,
        Attributes = new Dictionary<string, string>
        {
            ["category"] = category,
            ["user_id"] = comment.UserId ?? string.Empty,
            ["ip"] = comment.IpLocation ?? string.Empty,
            ["likes"] = comment.LikeCount.ToString(),
            ["replies"] = comment.ReplyCount.ToString(),
            ["created"] = comment.CreateTimeUnixSeconds.ToString(),
            ["is_author"] = comment.IsAuthor.ToString(),
            ["avatar_url"] = comment.UserAvatarUrl ?? string.Empty,
            ["image_url"] = comment.ImageUrl ?? string.Empty,
            [CommentReplies.AttributeName] = CommentReplies.Encode(comment.ReplyPreviews),
        },
    };

    public void Dispose() => Parser.Dispose();

    private static IReadOnlyDictionary<string, string> CreateMediaHeaders(string? referer)
    {
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = BilibiliConstants.UserAgent,
            ["Referer"] = referer ?? BilibiliConstants.Origin + "/",
            ["Origin"] = BilibiliConstants.Origin,
            ["Accept"] = "*/*",
        };
        if (!string.IsNullOrWhiteSpace(MyParserRuntime.BilibiliCookie))
        {
            headers["Cookie"] = MyParserRuntime.BilibiliCookie;
        }

        return headers;
    }
}
