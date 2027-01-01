using System.Globalization;
using System.Text.Json;
using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Infrastructure;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.Parsing;
using MyParser.Provider.Douyin.Parsing;
namespace MyParser.Provider.Douyin.Parsing;

public sealed class DouyinParseProvider(DouyinParser parser) : IIncomingMessageParseProvider, IProviderParseTextMatcher, IParseProviderWithParser, IProviderPriority, IProviderCommentPaginator, IDisposable
{
    public DouyinParser Parser { get; } = parser;
    public object ParserObject => Parser;

    public string Id => "douyin";
    public string Name => "抖音";
    public int Priority => 10;

    public bool CanHandle(string text) => DouyinParser.ContainsDouyinUrl(text)
                                          || DouyinUrlParser.ExtractBareAwemeId(text) is not null
                                          || DouyinShareCommandExtractor.ContainsShareCommand(text);

    public string? ExtractParseText(MessageEvent message)
    {
        var text = string.Concat(message.Segments.OfType<TextSegment>().Select(segment => segment.Text));
        return DouyinShareCommandExtractor.ExtractShareCommand(text);
    }

    public string? TryNormalizeParseText(string text, ProviderParseTextContext context)
    {
        if (context.IsUrlLike)
        {
            return text;
        }

        if (!context.IsAutoParse && DouyinUrlParser.ExtractBareAwemeId(text) is { } awemeId) return awemeId;
        return DouyinShareCommandExtractor.ExtractShareCommand(text);
    }

    public async Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        var result = await Parser.ParseAsync(text, cancellationToken);
        if (result.StandaloneMusic is { } music) return MapMusic(result, music);
        if (result.LiveRoom is { } room) return MapLive(result, room);

        var attributes = new Dictionary<string, string>
        {
            ["duration_ms"] = result.DurationMilliseconds.ToString(), ["likes"] = result.LikeCount.ToString(),
            ["comments"] = result.CommentCount.ToString(), ["shares"] = result.ShareCount.ToString(), ["plays"] = result.PlayCount.ToString(),
            ["music_title"] = result.MusicTitle ?? string.Empty, ["music_author"] = result.MusicAuthor ?? string.Empty,
            ["author_avatar_url"] = result.AuthorAvatarUrl ?? string.Empty,
            ["author_followers"] = result.AuthorFollowerCount.ToString(), ["author_region"] = result.AuthorRegion ?? string.Empty,
            ["create_time"] = result.CreateTimeUnixSeconds.ToString(), ["collects"] = result.CollectCount.ToString(),
            ["comment_cursor"] = result.CommentHasMore && result.CommentNextCursor > 0
                ? result.CommentNextCursor.ToString(CultureInfo.InvariantCulture) : string.Empty,
            ["comment_has_more"] = result.CommentHasMore.ToString(),
            ["is_gallery"] = result.IsGallery.ToString(),
            ["is_article"] = result.IsArticle.ToString(),
            ["is_story"] = result.IsStory.ToString(),
            ["is_25_story"] = result.Is25Story.ToString(),
            ["author_id"] = result.AuthorId ?? string.Empty,
        };
        for (var index = 0; index < result.Images.Count; index++)
        {
            attributes[$"gallery_clip_type_{index}"] = result.Images[index].ClipType?.ToString() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(result.Images[index].LivePhotoUrl))
                attributes[$"gallery_live_photo_{index}"] = result.Images[index].LivePhotoUrl!;
        }

        var articleAssets = result.ArticleBlocks
            .Where(block => block.Type == DouyinArticleBlockType.Image && !string.IsNullOrWhiteSpace(block.Url))
            .Select(block => new MediaAsset
            {
                Kind = MediaAssetKind.Image,
                Url = block.Url!,
                Referer = result.SourceUrl,
                RequestHeaders = CreateMediaHeaders(result.SourceUrl),
            });

        var articleContent = result.ArticleBlocks.Select(block => new MediaContentBlock
        {
            Kind = block.Type switch
            {
                DouyinArticleBlockType.Image => MediaContentKind.Image,
                DouyinArticleBlockType.Heading => MediaContentKind.Heading,
                DouyinArticleBlockType.Quote => MediaContentKind.Quote,
                _ => MediaContentKind.Text,
            },
            Text = block.Text ?? string.Empty,
            Url = block.Url ?? string.Empty,
            Caption = block.Caption ?? string.Empty,
            Level = block.HeadingLevel,
        });

        return new ParsedMedia
        {
            ProviderId = Id,
            ProviderName = Name,
            MediaId = result.AwemeId,
            SourceUrl = result.SourceUrl,
            Title = result.Title,
            Description = result.Description,
            AuthorName = result.AuthorName,
            AuthorId = result.AuthorId,
            PublishedAt = result.CreateTimeUnixSeconds is > 0 and <= 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds(result.CreateTimeUnixSeconds) : null,
            CoverUrl = result.CoverUrl,
            MusicUrl = result.MusicUrl,
            Tags = result.Tags,
            Kind = result.IsArticle ? ParsedMediaKind.Article : result.IsGallery ? ParsedMediaKind.Gallery : result.IsVideo ? ParsedMediaKind.Video : ParsedMediaKind.Other,
            Assets = (result.IsArticle
                ? articleAssets
                : result.Qualities.Select(quality => new MediaAsset
                    { Kind = MediaAssetKind.Video, Url = quality.Url, Label = quality.Label, Referer = result.SourceUrl, CacheKey = $"douyin:{result.AwemeId}:{quality.GearName}:{quality.Ratio}:{quality.Codec}", QualityId = quality.BitRate, Width = quality.Width, Height = quality.Height, FrameRate = quality.Fps, Codec = quality.Codec, FileNamePrefix = "douyin", RequestHeaders = CreateMediaHeaders(result.SourceUrl) })
                    .Concat(result.Images.Select(image => new MediaAsset
                    {
                        Kind = MediaAssetKind.Image,
                        Url = image.Url,
                        Referer = result.SourceUrl,
                        RequestHeaders = CreateMediaHeaders(result.SourceUrl),
                    })))
                    .Concat((result.IsGallery || result.IsArticle) && !string.IsNullOrWhiteSpace(result.MusicUrl)
                        ? [new MediaAsset
                        {
                            Kind = MediaAssetKind.Audio,
                            Url = result.MusicUrl,
                            Label = result.MusicTitle,
                            FileExtension = "mp3",
                            CacheKey = $"douyin:{result.AwemeId}:{(result.IsArticle ? "article" : "gallery")}-music",
                            FileNamePrefix = result.IsArticle ? "douyin-article-music" : "douyin-gallery-music",

                            RequestHeaders = CreateMediaHeaders(result.SourceUrl),
                        }]
                        : [])
                    .ToArray(),
            Attributes = attributes,
            Content = articleContent
                .Concat(result.Comments.Select(comment => ToCommentBlock(comment, "comment")))
                .Concat(result.OverflowComments.Select(comment => ToCommentBlock(comment, "comment_overflow")))
                .ToArray(),
        };
    }

    private ParsedMedia MapLive(DouyinParseResult result, DouyinLiveRoom room)
    {
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = DouyinConstants.UserAgent, ["Referer"] = "https://live.douyin.com/",
            ["Origin"] = "https://live.douyin.com", ["Accept"] = "*/*",
        };
        var start = room.IsLive && result.CreateTimeUnixSeconds is > 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(result.CreateTimeUnixSeconds) : (DateTimeOffset?)null;
        return new ParsedMedia
        {
            ProviderId = Id, ProviderName = Name, MediaId = result.AwemeId, Kind = ParsedMediaKind.Live,
            SourceUrl = result.SourceUrl, Title = result.Title, CoverUrl = result.CoverUrl, Tags = result.Tags,
            AuthorName = result.AuthorName, AuthorId = result.AuthorId,
            Assets = room.Streams.Select((stream, index) => new MediaAsset
            {
                Kind = MediaAssetKind.LiveStream, Url = stream.Url, Protocol = "http_hls", Format = "ts",
                QualityId = stream.Quality, CdnIndex = index, RequestHeaders = headers,
            }).ToArray(),
            Attributes = new Dictionary<string, string>
            {
                ["room_id"] = room.WebRid ?? result.AwemeId,
                ["live_status"] = room.IsLive ? "1" : "0",
                ["live_start"] = start?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                ["author_avatar_url"] = result.AuthorAvatarUrl ?? string.Empty,
                ["author_followers"] = result.AuthorFollowerCount.ToString(CultureInfo.InvariantCulture),
                ["audience_count"] = room.AudienceCount ?? string.Empty,
            },
        };
    }

    internal static ParsedMedia MapMusic(DouyinParseResult result, DouyinStandaloneMusic music)
    {
        var attributes = new Dictionary<string, string>
        {
            ["duration_ms"] = result.DurationMilliseconds.ToString(CultureInfo.InvariantCulture),
            ["author_avatar_url"] = result.AuthorAvatarUrl ?? string.Empty,
            ["music_is_original_sound"] = music.IsOriginalSound ? "true" : "false",
        };
        if (music.Album is { } album) attributes["music_album"] = album;
        if (music.Artists.Count > 0) attributes["music_artists"] = string.Join(" / ", music.Artists);
        AddCount("music_user_count", music.UserCount);
        AddCount("music_collect_count", music.CollectCount);
        AddCount("music_material_use_count", music.MaterialUseCount);

        return new ParsedMedia
        {
            ProviderId = "douyin",
            ProviderName = "抖音",
            MediaId = result.AwemeId,
            Kind = ParsedMediaKind.Track,
            SourceUrl = result.SourceUrl,
            Title = result.Title,
            AuthorName = result.AuthorName,
            CoverUrl = result.CoverUrl,
            MusicUrl = result.MusicUrl,
            Attributes = attributes,
            Assets = result.MusicUrl is { } url ? [new MediaAsset
            {
                Kind = MediaAssetKind.Audio,
                Url = url,
                Label = result.Title,
                Referer = result.SourceUrl,
                FileExtension = "mp3",
                CacheKey = $"douyin:{result.AwemeId}:standalone-music",
                FileNamePrefix = "抖音原声",
                RequestHeaders = new Dictionary<string, string> { ["User-Agent"] = DouyinConstants.UserAgent },
            }] : [],
        };

        void AddCount(string key, long? count)
        {
            if (count is >= 0) attributes[key] = count.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    int IProviderCommentPaginator.GetCommentPageSize(PluginConfig config) => config.DouyinCommentCount;

    public async Task<CommentPageResult?> FetchCommentsPageAsync(
        ParsedMedia media,
        string cursor,
        int count,
        CancellationToken cancellationToken = default)
    {
        if (media.Kind == ParsedMediaKind.Track || string.IsNullOrWhiteSpace(media.MediaId)) return null;
        // An empty cursor requests the first page; later pages use the API's numeric cursor.
        long numericCursor = 0;
        if (!string.IsNullOrWhiteSpace(cursor)
            && (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out numericCursor)
                || numericCursor < 0)) return null;
        var isGallery = string.Equals(media.Attributes.GetValueOrDefault("is_gallery"), bool.TrueString, StringComparison.OrdinalIgnoreCase);
        var authorId = media.Attributes.GetValueOrDefault("author_id");
        var fetched = await Parser.FetchCommentsPageAsync(
            media.MediaId,
            string.IsNullOrWhiteSpace(authorId) ? media.AuthorId : authorId,
            media.SourceUrl,
            isGallery,
            numericCursor,
            count,
            cancellationToken);
        var blocks = fetched.Comments.Select(comment => ToCommentBlock(comment, "comment"))
            .Concat(fetched.OverflowComments.Select(comment => ToCommentBlock(comment, "comment_overflow")))
            .ToArray();
        return new CommentPageResult(
            blocks,
            fetched.HasMore && fetched.NextCursor > 0 ? fetched.NextCursor.ToString(CultureInfo.InvariantCulture) : null,
            fetched.HasMore || fetched.OverflowComments.Count > 0);
    }

    private static MediaContentBlock ToCommentBlock(DouyinCommentInfo comment, string category)
    {
        var attributes = new Dictionary<string, string>
        {
            ["category"] = category,
            ["user_id"] = comment.DisplayUserId ?? comment.UserId ?? string.Empty,
            ["ip"] = comment.IpLabel ?? string.Empty,
            ["likes"] = comment.LikeCount.ToString(),
            ["replies"] = comment.ReplyCount.ToString(),
            ["created"] = comment.CreateTimeUnixSeconds.ToString(),
            ["is_author"] = comment.IsAuthor.ToString(),
            ["avatar_url"] = comment.UserAvatarUrl ?? string.Empty,
            ["image_url"] = comment.ImageUrls.FirstOrDefault() ?? string.Empty,
            ["gif_url"] = comment.GifUrl ?? string.Empty,
            [CommentReplies.AttributeName] = CommentReplies.Encode(comment.ReplyPreviews),
        };
        if (comment.ImageUrls.Count > 1)
            attributes["image_urls"] = JsonSerializer.Serialize(comment.ImageUrls);
        if (comment.GifUrls.Count > 1)
            attributes["gif_urls"] = JsonSerializer.Serialize(comment.GifUrls);
        return new MediaContentBlock
        {
            Kind = MediaContentKind.Text,
            Text = comment.Text,
            Caption = comment.UserName,
            Attributes = attributes,
        };
    }

    public void Dispose() => Parser.Dispose();

    private static IReadOnlyDictionary<string, string> CreateMediaHeaders(string? referer)
    {
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = DouyinConstants.UserAgent,
            ["Accept"] = "application/json, text/plain, */*",
            ["Accept-Language"] = "zh-CN,zh;q=0.9,en;q=0.8",
            ["Referer"] = referer ?? DouyinConstants.HomeUrl,
        };
        if (!string.IsNullOrWhiteSpace(MyParserRuntime.DouyinCookie)) headers["Cookie"] = MyParserRuntime.DouyinCookie;
        return headers;
    }
}
