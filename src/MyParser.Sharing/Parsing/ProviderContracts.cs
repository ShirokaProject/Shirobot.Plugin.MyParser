using System.Net;
using Avalonia.Media.Imaging;
using Avalonia.Controls;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace Shirobot.Plugin.MyParser.Parsing;

public interface IParseProviderWithParser : IParseProvider
{
    object ParserObject { get; }
}

public interface IParserHttpClientAccessor
{
    HttpClient HttpClient { get; }
}

public interface IVideoDownloadGate
{
    void EnsureVideoDownloadAllowed();
}

public interface IProviderTextNormalizer
{
    string? NormalizeParseText(string text);
}

public interface IIncomingProviderTextNormalizer
{
    string? NormalizeParseText(MessageEvent message);
}

public interface IProviderParseTextMatcher
{
    string? TryNormalizeParseText(string text, ProviderParseTextContext context);
}

public sealed record ProviderParseTextContext(bool IsAutoParse, bool IsUrlLike);

public interface ICookieValidator
{
    bool LooksLikeCookie(string cookie);
}

public interface IProviderCookieStore
{
    IReadOnlyList<ProviderCookieDescriptor> CookieDescriptors { get; }
}

public interface IProviderAutoParsePolicy
{
    bool IsAutoParseEnabled(PluginConfig config);
}

public interface IProviderAvailabilityPolicy
{
    bool IsProviderEnabled(PluginConfig config);
}

public enum ProviderCardPurpose
{
    Main,
    Lyrics,
    Article,
    Comments,
}

public interface IProviderMediaCardRenderer
{
    Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default);
}

/// <summary>Renders the complete article as an ordered set of cards, within the page limit when supplied.</summary>
public interface IProviderArticleCardRenderer : IProviderMediaCardRenderer
{
    Task<IReadOnlyList<string>> RenderArticleAsync(ParsedMedia media, int? maxPages, CancellationToken cancellationToken);
}

public interface IProviderMediaCardRendererFactory
{
    IProviderMediaCardRenderer CreateMediaCardRenderer(ProviderCardRenderContext context);
}

public sealed record ProviderCardRenderContext(
    IBotContext BotContext,
    PluginConfig Config,
    IProviderHostServices HostServices);

public interface IProviderResultMessageClassifier
{
    bool IsPluginResultMessage(string text);
}

public interface IProviderCommandContributor
{
    IReadOnlyList<ProviderCommandDescriptor> CreateCommands(ProviderCommandContext context);
}

public interface IProviderPriority
{
    int Priority { get; }
}

public sealed record ProviderCookieDescriptor(
    string ProviderId,
    string DisplayName,
    string FileName,
    Action<string> ApplyCookie,
    Func<string, bool>? ValidateCookie = null,
    bool CreateIfMissing = true,
    string? EmptyHint = null,
    string? InvalidHint = null);

public interface IMyParserProviderModule
{
    string Id { get; }
    IReadOnlyList<IParseProvider> CreateProviders(PluginConfig config);
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class MyParserProviderAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

/// <summary>解析请求要发送的内容。</summary>
public enum ParseRequestMode
{
    /// <summary>完整解析：封面、媒体以及（按配置）评论卡片。</summary>
    Full,
    /// <summary>只发评论卡片（#评论解析）。</summary>
    CommentsOnly,
}

public interface IProviderMessageHandler : IDisposable
{
    string ProviderId { get; }
    Task ParseAndReplyAsync(
        MessageEvent message,
        string text,
        bool silentProviderMismatch = false,
        CancellationToken cancellationToken = default,
        ParseRequestMode mode = ParseRequestMode.Full);
}

public interface IProviderRuntimeModule
{
    IReadOnlyList<string> ProviderIds { get; }
    void LoadRuntime(ProviderRuntimeContext context);
    void ReloadRuntime(ProviderRuntimeContext context);
    Task LogRuntimeStatusAsync(ProviderRuntimeContext context);
    IReadOnlyList<ProviderCommandDescriptor> CreateCommands(ProviderCommandContext context);
    bool IsPluginResultMessage(string text);
    bool IsAutoParseEnabled(PluginConfig config);
}

public interface IProviderReplyParseTextBuilder
{
    string? TryBuildParseText(MessageEvent message);
    bool IsDeferredParseText(string text);
}

public sealed record CommentPageResult(
    IReadOnlyList<MediaContentBlock> Comments,
    string? NextCursor,
    bool HasMore);

public interface IProviderCommentPaginator
{
    int GetCommentPageSize(PluginConfig config) => 10;

    /// <summary>Fetch comments; an empty cursor requests the first page.</summary>
    Task<CommentPageResult?> FetchCommentsPageAsync(
        ParsedMedia media,
        string cursor,
        int count,
        CancellationToken cancellationToken = default);
}

public interface IProviderHostServices
{
    Task ReactAsync(MessageEvent message, string faceId, string platformName);
    Task RemoveReactionAsync(MessageEvent message, string faceId, string platformName);
    Task<SentMessage> ReplyTextAsync(PluginConfig config, MessageEvent message, string text);
    /// <summary>通过统一状态卡片回复操作提示。</summary>
    Task ReplyNoticeAsync(PluginConfig config, MessageEvent message, string providerName,
        string title, string description, string hint = "");
    Task ReportFailureAsync(
        PluginConfig config,
        MessageEvent message,
        string providerName,
        ProviderFailureKind kind,
        Exception? exception = null,
        string? diagnosticContext = null);
    Task<SentMessage> SendImageAsync(MessageEvent message, ImageSegment segment);
    Task<SentMessage> SendSegmentsAsync(MessageEvent message, IReadOnlyList<MessageSegment> segments);
    Task RunLoggedBackgroundAsync(string description, Func<Task> action);
    string ResolveCookiePath(string fileName);
    Task<string> UploadLocalVideoFileAsync(PluginConfig config, MessageEvent message, string? localVideoPath, string platformName, string mediaId);
    Task<string> UploadLocalFileAsync(PluginConfig config, MessageEvent message, string? localPath, string platformName, string mediaId, bool preferBase64 = false);
    string GetMessageScene(MessageEvent message);
    string GetUriMode(string uri);
    string PreviewUri(string? uri, int maxLength = 180);
    void UnregisterLocalVideoFile(string? path);
    Task<string> RenderCardUriAsync<TControl>(object? model, string providerId, string mediaId,
        CancellationToken cancellationToken = default, ControlRenderOptions? options = null) where TControl : Control, new();
    Task<string> RenderCardUriAsync<TControl>(object? model, string providerId, string mediaId,
        CancellationToken cancellationToken, ControlRenderOptions? options, bool preserveDetail) where TControl : Control, new() =>
        RenderCardUriAsync<TControl>(model, providerId, mediaId, cancellationToken, options);
    Task<string> BuildRenderedCardUriAsync(
        byte[] png, string providerId, string mediaId, CancellationToken cancellationToken = default);
    Task<ProviderImageBuildResult> BuildProviderImageAsync(
        ProviderImageBuildRequest request,
        CancellationToken cancellationToken = default);
    Task<ProviderLocalVideoSegmentResult> BuildLocalVideoSegmentAsync(
        PluginConfig config,
        ProviderLocalVideoSegmentRequest request,
        CancellationToken cancellationToken = default);
    Task<(string FileUri, string LocalPath)> DownloadProviderVideoAsync(
        PluginConfig config,
        ProviderVideoDownloadRequest request,
        CancellationToken cancellationToken = default);
    Task<(string FileUri, string LocalPath)> DownloadMuxedProviderVideoAsync(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        CancellationToken cancellationToken = default);
    Task<ProviderLiveReplayClipDownloadResult> DownloadLiveReplayClipAsync(
        PluginConfig config,
        ProviderLiveReplayClipDownloadRequest request,
        CancellationToken cancellationToken = default);
    Task<(string FileUri, string LocalPath)> DownloadProviderAudioAsync(
        PluginConfig config,
        ProviderAudioDownloadRequest request,
        CancellationToken cancellationToken = default);
    Task<string> BuildLivePhotoVideoAsync(
        PluginConfig config,
        ProviderLivePhotoVideoRequest request,
        CancellationToken cancellationToken = default);
    Task<string> MuxLoopingVideoWithAudioAsync(
        PluginConfig config,
        string videoPath,
        string? audioPath,
        CancellationToken cancellationToken = default,
        int loopCount = 3);
    Task<string> CreateStillImageVideoWithAudioAsync(
        PluginConfig config,
        string imagePath,
        string audioPath,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProviderRecordVariant>> BuildSilkRecordVariantsAsync(
        PluginConfig config,
        ProviderRecordBuildRequest request,
        CancellationToken cancellationToken = default);
    Task<string> BuildRecordUriAsync(string localPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TResult>> SelectParallelOrderedAsync<TSource, TResult>(
        IEnumerable<TSource> source,
        int maxConcurrency,
        Func<TSource, Task<TResult>> selector);
    Bitmap? DecodeBase64ImageForRender(string uri);
    Bitmap? DecodeImageFileForRender(string path);
    Bitmap? DecodeBase64ImageForRender(string uri, int maxWidth, int maxHeight) => DecodeBase64ImageForRender(uri);
    Bitmap? DecodeImageFileForRender(string path, int maxWidth, int maxHeight) => DecodeImageFileForRender(path);
    Task<long> DownloadAsync(
        HttpRangeDownloadRequest request,
        CancellationToken cancellationToken = default);
}

public enum ProviderFailureKind
{
    Parse,
    Timeout,
    AuthenticationRequired,
    UnsupportedContent,
    MediaDelivery,
    Unexpected,
}

public interface IProviderClassifiedException
{
    ProviderFailureKind FailureKind { get; }
}

public sealed record ProviderMessageHandlerContext(
    IBotContext BotContext,
    PluginConfig Config,
    IParseProvider PrimaryProvider,
    IProviderHostServices HostServices,
    IProviderMediaCardRenderer? CardRenderer = null,
    Func<MessageEvent, string, Task>? ReplyPreviewHandler = null)
{
    public IMyParserProviderModule? Module { get; init; }
}

public sealed record ProviderRuntimeContext(
    IBotContext BotContext,
    PluginConfig Config,
    IProviderHostServices HostServices,
    IParseProvider? PrimaryProvider = null);

public sealed record ProviderCommandContext(
    IBotContext BotContext,
    PluginConfig Config,
    IProviderHostServices HostServices,
    IParseProvider? PrimaryProvider,
    IProviderMessageHandler? MessageHandler);

public sealed record ProviderCommandDescriptor(
    string Command,
    Func<MessageEvent, Task> HandleAsync);

public enum ProviderVideoValidationKind
{
    None,
    Mp4,
    Mp4OrWebM,
}

public sealed record ProviderImageBuildRequest(
    string PlatformDisplayName,
    string? ImageUrl,
    string? Referer,
    string FilePrefix,
    Action<HttpRequestMessage>? ConfigureRequest = null,
    long MaxBytes = 10 * 1024L * 1024L,
    bool PersistLocalFile = false);

public sealed record ProviderImageBuildResult(string Uri, string? LocalPath);

/// <summary>Local resources used to render a Live Photo as a shareable video.</summary>
public sealed record ProviderLivePhotoVideoRequest(
    string MotionVideoPath,
    string? KeyPhotoPath,
    string? BackgroundAudioPath = null,
    int LoopCount = 3);

public sealed record ProviderLocalVideoSegmentRequest(
    string PlatformDisplayName,
    string MediaId,
    string LocalPath,
    string? FileUri,
    string? ThumbUri = null,
    string IdentifierName = "media_id")
{
    public int VideoWidth { get; init; }
    public int VideoHeight { get; init; }
}

public sealed record ProviderLocalVideoSegmentResult(
    VideoSegment Segment,
    string UriMode,
    string VideoUri,
    long FileSize,
    bool RegisteredToHttpServer);

public sealed record ProviderVideoDownloadRequest(
    string PlatformId,
    string PlatformDisplayName,
    string MediaId,
    string CacheKey,
    IReadOnlyList<string> CandidateUrls,
    string DownloadDirectory,
    string FileNamePrefix,
    string FileExtension,
    Func<HttpMethod, string, string?, HttpRequestMessage> CreateRequest,
    ProviderVideoValidationKind ValidationKind = ProviderVideoValidationKind.Mp4,
    string IdentifierName = "media_id");

public sealed record ProviderMuxedVideoDownloadRequest(
    string PlatformId,
    string PlatformDisplayName,
    string MediaId,
    string CacheKeyPrefix,
    string? Title,
    string DownloadDirectory,
    IReadOnlyList<ProviderMuxedMediaStream> VideoStreams,
    IReadOnlyList<ProviderMuxedMediaStream> AudioStreams,
    Func<HttpMethod, string, string?, HttpRequestMessage> CreateRequest,
    string IdentifierName = "media_id");

public sealed record ProviderMuxedMediaStream(
    string StreamId,
    string Url,
    IReadOnlyList<string> BackupUrls,
    int QualityId,
    string QualityName,
    int Width,
    int Height,
    double Fps,
    string CodecName,
    bool IsAudio)
{
    public IEnumerable<string> UrlCandidates => string.IsNullOrWhiteSpace(Url) ? BackupUrls : new[] { Url }.Concat(BackupUrls);
}

public sealed record ProviderLiveReplayClipDownloadRequest(
    string PlatformId,
    string PlatformDisplayName,
    string MediaId,
    string DownloadDirectory,
    IReadOnlyList<ProviderLiveReplayStream> Streams,
    Func<HttpMethod, string, string?, HttpRequestMessage> CreatePlaylistRequest,
    Func<HttpMethod, string, string?, HttpRequestMessage> CreateSegmentRequest,
    Func<ProviderLiveReplayStream, int> StreamRank,
    string IdentifierName = "room_id");

public sealed record ProviderLiveReplayStream(
    string Protocol,
    string Format,
    string Codec,
    int CurrentQn,
    int CdnIndex,
    string Url);

public sealed record ProviderLiveReplayClipDownloadResult(
    string FileUri,
    string LocalPath,
    ProviderLiveReplayStream Stream,
    int SelectedSegments,
    int TotalSegments,
    double ActualSeconds,
    string PlaylistPath);

public sealed record ProviderAudioDownloadRequest(
    string PlatformId,
    string PlatformDisplayName,
    string MediaId,
    string CacheKey,
    string Url,
    string DownloadDirectory,
    string FileNamePrefix,
    string FileExtension,
    Func<HttpMethod, string, string?, HttpRequestMessage> CreateRequest,
    string IdentifierName = "media_id");

public sealed record ProviderRecordBuildRequest(
    string PlatformId,
    string PlatformDisplayName,
    string MediaId,
    string LocalAudioPath,
    string FileNamePrefix)
{
    /// <summary>每段语音的最大秒数；null 表示不分段。</summary>
    public int? MaxSegmentSeconds { get; init; }
}

public sealed record ProviderRecordVariant(
    string Name,
    string DisplayName,
    string Description,
    string Path,
    int SilkRate);

public sealed record HttpRangeDownloadRequest(
    string Url,
    string Path,
    string MediaId,
    long MaxBytes,
    bool EnableParallel,
    long MinParallelBytes,
    int SegmentCount,
    Func<HttpMethod, string?, HttpRequestMessage> CreateRequest,
    Func<HttpStatusCode, Exception> CreateHttpException,
    Func<long, Exception> CreateTooLargeException,
    Func<Exception> CreateExceededLimitException,
    string? HttpProxy = null);
