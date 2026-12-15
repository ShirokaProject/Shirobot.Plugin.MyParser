namespace MyParser.Provider.Douyin.Models;

public sealed record DouyinParseResult
{
    public required string AwemeId { get; init; }
    public DouyinLiveRoom? LiveRoom { get; init; }
    public bool IsStory { get; init; }
    public bool Is25Story { get; init; }
    public string? SourceUrl { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? AuthorName { get; init; }
    public string? AuthorId { get; init; }
    public string? AuthorAvatarUrl { get; init; }
    public long AuthorFollowerCount { get; init; }
    public string? AuthorRegion { get; init; }
    public long DurationMilliseconds { get; init; }
    public long CreateTimeUnixSeconds { get; init; } = 0;
    public string? CoverUrl { get; init; }
    public string? CoverSource { get; init; }
    public string? VideoUrl { get; init; }
    public string? LocalVideoPath { get; set; }
    public string? LocalVideoFileUri { get; set; }
    public bool LocalVideoRegisteredToHttpServer { get; set; }
    public string? MusicUrl { get; init; }
    public string? MusicTitle { get; init; }
    public string? MusicAuthor { get; init; }
    public DouyinStandaloneMusic? StandaloneMusic { get; init; }
    public long LikeCount { get; init; }
    public long CollectCount { get; init; }
    public long CommentCount { get; init; }
    public long ShareCount { get; init; }
    public long PlayCount { get; init; }
    public List<string> Tags { get; init; } = [];
    public List<DouyinVideoQuality> Qualities { get; init; } = [];
    public List<DouyinImageInfo> Images { get; init; } = [];
    public List<DouyinArticleBlock> ArticleBlocks { get; init; } = [];
    public List<DouyinCommentInfo> Comments { get; init; } = [];
    public List<DouyinCommentInfo> OverflowComments { get; init; } = [];
    public long CommentNextCursor { get; init; }
    public bool CommentHasMore { get; init; }
    public bool IsArticle => ArticleBlocks.Count > 0;
    public bool IsGallery => !IsArticle && Images.Count > 0;
    public bool IsVideo => !IsArticle && !string.IsNullOrWhiteSpace(VideoUrl);
}

public sealed record DouyinLiveRoom(string? WebRid, bool IsLive, string? AudienceCount,
    IReadOnlyList<DouyinLiveStream> Streams);

public sealed record DouyinLiveStream(string Url, int Quality);

public sealed record DouyinStandaloneMusic(
    bool IsOriginalSound,
    string? Album,
    IReadOnlyList<string> Artists,
    long? UserCount,
    long? CollectCount,
    long? MaterialUseCount);

public sealed record DouyinVideoQuality
{
    public required string Url { get; init; }
    public string? Uri { get; init; }
    public string Label { get; init; } = "默认";
    public string Ratio { get; init; } = string.Empty;
    public int BitRate { get; init; }
    public int Fps { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Codec { get; init; } = string.Empty;
    public string GearName { get; init; } = string.Empty;
    public bool IsByteVc1 { get; init; }
}

public sealed record DouyinImageInfo
{
    public required string Url { get; init; }
    public string? LivePhotoUrl { get; init; }
    public long? ClipType { get; init; }
}

public sealed record DouyinCommentInfo
{
    public required string CommentId { get; init; }
    public required string Text { get; init; }
    public string UserName { get; init; } = "未知用户";
    public string? UserId { get; init; }
    public string? DisplayUserId { get; init; }
    public string? UserAvatarUrl { get; init; }
    public List<string> ImageUrls { get; init; } = [];
    public List<string> GifUrls { get; init; } = [];
    public string? GifUrl => GifUrls.FirstOrDefault();
    public string? IpLabel { get; init; }
    public long LikeCount { get; init; }
    public long ReplyCount { get; init; }
    public long CreateTimeUnixSeconds { get; init; }
    public bool IsAuthor { get; init; }
    public IReadOnlyList<Shirobot.Plugin.MyParser.Parsing.CommentReplyPreview> ReplyPreviews { get; init; } = [];
}

internal sealed class DouyinContentUnavailableException(string message) : DouyinParseException(message);

internal sealed class DouyinLoginRequiredException(string message) : DouyinParseException(message)
{
    public override ProviderFailureKind FailureKind => ProviderFailureKind.AuthenticationRequired;
}

public class DouyinParseException(string message) : Exception(message), IProviderClassifiedException
{
    public virtual ProviderFailureKind FailureKind => ProviderFailureKind.Parse;
}

public sealed class DouyinUnsupportedWorkTypeException(string message) : DouyinParseException(message)
{
    public override ProviderFailureKind FailureKind => ProviderFailureKind.UnsupportedContent;
}

public enum DouyinArticleBlockType
{
    Text,
    Heading,
    Quote,
    Image,
}

public sealed record DouyinArticleBlock
{
    public DouyinArticleBlockType Type { get; init; }
    public string? Text { get; init; }
    public string? Url { get; init; }
    public string? Caption { get; init; }
    public int HeadingLevel { get; init; }
}
