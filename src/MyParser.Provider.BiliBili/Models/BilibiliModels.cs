namespace MyParser.Provider.BiliBili.Models;

public sealed record BilibiliParseResult
{
    public required string Bvid { get; init; }
    public long Aid { get; init; }
    public long Cid { get; init; }
    public int Page { get; init; } = 1;
    public int PageCount { get; init; } = 1;
    public bool IsPreview { get; init; }
    public string? SourceUrl { get; init; }
    public string? Title { get; init; }
    public string? PartTitle { get; init; }
    public long PublishTimestamp { get; init; }
    public string? CategoryName { get; init; }
    public string? AuthorLocation { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? Description { get; init; }
    public string? AuthorName { get; init; }
    public string? AuthorId { get; init; }
    public string? AuthorAvatarUrl { get; init; }
    /// <summary>头像框（装扮挂件）图片，没有佩戴时为空。</summary>
    public string? AuthorPendantUrl { get; init; }
    public string? CoverUrl { get; init; }
    public long DurationSeconds { get; init; }
    public long ViewCount { get; init; }
    public long LikeCount { get; init; }
    public long CoinCount { get; init; }
    public long FavoriteCount { get; init; }
    public long ShareCount { get; init; }
    public long ReplyCount { get; init; }
    public IReadOnlyList<BilibiliCommentInfo> Comments { get; init; } = [];
    internal IReadOnlyList<BilibiliCommentInfo> OverflowComments { get; init; } = [];
    internal string? CommentNextOffset { get; init; }
    public List<BilibiliMediaStream> VideoStreams { get; init; } = [];
    public List<BilibiliMediaStream> AudioStreams { get; init; } = [];
    public BilibiliMediaStream? SelectedVideo => VideoStreams.FirstOrDefault();
    public BilibiliMediaStream? SelectedAudio => AudioStreams.FirstOrDefault();
    public string? LocalVideoPath { get; set; }
    public string? LocalVideoFileUri { get; set; }
    public bool LocalVideoRegisteredToHttpServer { get; set; }
    public bool IsVideo => SelectedVideo is not null && SelectedAudio is not null;
}

internal sealed record BilibiliCommentPage(
    IReadOnlyList<BilibiliCommentInfo> Comments,
    IReadOnlyList<BilibiliCommentInfo> OverflowComments,
    string? NextOffset);

public sealed record BilibiliCommentInfo
{
    public required string CommentId { get; init; }
    public required string Message { get; init; }
    public string UserName { get; init; } = "未知用户";
    public string? UserId { get; init; }
    public string? UserAvatarUrl { get; init; }
    public string? ImageUrl { get; init; }
    public string? IpLocation { get; init; }
    public long LikeCount { get; init; }
    public long ReplyCount { get; init; }
    public long CreateTimeUnixSeconds { get; init; }
    public bool IsAuthor { get; init; }
    public IReadOnlyList<Shirobot.Plugin.MyParser.Parsing.CommentReplyPreview> ReplyPreviews { get; init; } = [];
}

public sealed record BilibiliMultiPageParseResult
{
    public required string Bvid { get; init; }
    public long Aid { get; init; }
    public long PublishTimestamp { get; init; }
    public string? CategoryName { get; init; }
    public string? AuthorLocation { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public long DurationSeconds { get; init; }
    public long ViewCount { get; init; }
    public long LikeCount { get; init; }
    public long CoinCount { get; init; }
    public long FavoriteCount { get; init; }
    public long ShareCount { get; init; }
    public string? SourceUrl { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? AuthorName { get; init; }
    public string? AuthorId { get; init; }
    public string? AuthorAvatarUrl { get; init; }
    public string? CoverUrl { get; init; }
    public int RequestedPage { get; init; } = 1;
    public IReadOnlyList<BilibiliVideoPageInfo> Pages { get; init; } = [];
    public int PageCount => Pages.Count;
}

public sealed record BilibiliVideoPageInfo
{
    public int Page { get; init; }
    public long Cid { get; init; }
    public string? PartTitle { get; init; }
    public long DurationSeconds { get; init; }
    public string SourceUrl { get; init; } = string.Empty;
    public string? CoverUrl { get; init; }
}

public sealed record BilibiliMediaStream
{
    public required string StreamId { get; init; }
    public required string Url { get; init; }
    public List<string> BackupUrls { get; init; } = [];
    public int QualityId { get; init; }
    public string QualityName { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public double Fps { get; init; }
    public int Bandwidth { get; init; }
    public int CodecId { get; init; }
    public string CodecName { get; init; } = string.Empty;
    public string Codecs { get; init; } = string.Empty;
    public string MimeType { get; init; } = string.Empty;
    public bool IsAudio { get; init; }
    public IEnumerable<string> UrlCandidates => string.IsNullOrWhiteSpace(Url) ? BackupUrls : new[] { Url }.Concat(BackupUrls);
}

public class BilibiliParseException(string message) : Exception(message), IProviderClassifiedException
{
    public virtual ProviderFailureKind FailureKind => ProviderFailureKind.Parse;
}

internal sealed class BilibiliVideoUnavailableException(string message) : BilibiliParseException(message);

public sealed class BilibiliLoginRequiredException(string message) : BilibiliParseException(message)
{
    public override ProviderFailureKind FailureKind => ProviderFailureKind.AuthenticationRequired;
}
