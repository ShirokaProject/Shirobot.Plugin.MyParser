using Avalonia.Media.Imaging;
using Avalonia.Controls;
using ShiroBot.AvaloniaSdk;
using System.Net;
using Shirobot.Plugin.MyParser.MessageHandling;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using Shirobot.Plugin.MyParser.Downloading;
using Shirobot.Plugin.MyParser.Media;
using Shirobot.Plugin.MyParser.CardRendering;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Plugin;

namespace Shirobot.Plugin.MyParser;

internal sealed class ProviderHostServices : IProviderHostServices, IDisposable
{
    private readonly IBotContext context;
    private readonly PluginConfig pluginConfig;
    private readonly ProviderMessageSender _messageSender;
    private readonly ProviderReactionService _reactionService;
    private readonly ProviderFailureReporter _failureReporter;
    private readonly ProviderStatusSender _statusSender;
    private readonly ProviderLocalFileService _localFiles;
    private LocalVideoHttpServer? _localVideoHttpServer;
    private readonly Lock _localMediaHttpLock = new();

    internal ArticleImageReplies ArticleImageReplies { get; }
    internal ParseTaskManager? TaskManager { get; set; }

    public ProviderHostServices(IBotContext context, PluginConfig pluginConfig)
    {
        this.context = context;
        this.pluginConfig = pluginConfig;
        string? ResolveLocalUrl(Uri uri) => _localVideoHttpServer?.ResolveRegisteredPath(uri);
        ArticleImageReplies = new ArticleImageReplies(ResolveLocalUrl);
        _messageSender = new ProviderMessageSender(context, new ImageUploadPreparation(
            ResolveLocalUrl,
            (bytes, extension) => BuildImageUriAsync(bytes, "upload_image", extension, CancellationToken.None),
            pluginConfig)) { ResolveRegisteredPath = ResolveLocalUrl, Config = pluginConfig };
        _reactionService = new ProviderReactionService(context);
        _statusSender = new ProviderStatusSender(_messageSender, this);
        _failureReporter = new ProviderFailureReporter(_statusSender);
        _localFiles = new ProviderLocalFileService(context, _messageSender);
    }

    public Task ReactAsync(IncomingMessage message, string faceId, string platformName)
    {
        return _reactionService.AddAsync(message, faceId, platformName);
    }

    public Task RemoveReactionAsync(IncomingMessage message, string faceId, string platformName)
    {
        return _reactionService.RemoveAsync(message, faceId, platformName);
    }

    public Task<SendMessageResult> ReplyTextAsync(PluginConfig config, IncomingMessage message, string text)
    {
        return _messageSender.ReplyTextAsync(config, message, text);
    }

    public Task ReportFailureAsync(PluginConfig config, IncomingMessage message, string providerName,
        ProviderFailureKind kind, Exception? exception = null, string? diagnosticContext = null)
    {
        return _failureReporter.ReportAsync(config, message, providerName, kind, exception, diagnosticContext);
    }

    public Task ReplyNoticeAsync(PluginConfig config, IncomingMessage message, string providerName,
        string title, string description, string hint = "") =>
        _statusSender.SendAsync(config, message, new ProviderStatus(providerName, "操作提示", title, description, hint));

    public Task<SendMessageResult> SendImageAsync(IncomingMessage message, ImageOutgoingSegment segment)
    {
        return _messageSender.SendImageAsync(message, segment);
    }

    public Task<SendMessageResult> SendSegmentsAsync(IncomingMessage message, IReadOnlyList<OutgoingSegment> segments)
    {
        return _messageSender.SendSegmentsAsync(message, segments);
    }

    public Task RunLoggedBackgroundAsync(string description, Func<Task> action)
    {
        return _localFiles.RunLoggedBackgroundAsync(description, action);
    }

    public string ResolveCookiePath(string fileName)
    {
        return _localFiles.ResolveCookiePath(fileName);
    }

    public Task<string> UploadLocalVideoFileAsync(PluginConfig config, IncomingMessage message, string? localVideoPath, string platformName, string mediaId)
    {
        return _localFiles.UploadLocalVideoFileAsync(config, message, localVideoPath, platformName, mediaId);
    }

    public Task<string> UploadLocalFileAsync(PluginConfig config, IncomingMessage message, string? localPath, string platformName, string mediaId, bool preferBase64 = false)
    {
        return _localFiles.UploadLocalFileAsync(config, message, localPath, platformName, mediaId, preferBase64);
    }

    public string GetMessageScene(IncomingMessage message) => _localFiles.GetMessageScene(message);

    public string GetUriMode(string uri) => MediaUriFormatter.GetUriMode(uri);

    public string PreviewUri(string? uri, int maxLength = 180) => MediaUriFormatter.PreviewUri(uri, maxLength);

    public void UnregisterLocalVideoFile(string? path) => _localVideoHttpServer?.UnregisterFile(path);

    public Task<string> RenderCardUriAsync<TControl>(object? model, string providerId, string mediaId,
        CancellationToken cancellationToken = default, ControlRenderOptions? options = null) where TControl : Control, new() =>
        RenderCardUriAsync<TControl>(model, providerId, mediaId, cancellationToken, options, preserveDetail: false);

    public Task<string> RenderCardUriAsync<TControl>(object? model, string providerId, string mediaId,
        CancellationToken cancellationToken, ControlRenderOptions? options, bool preserveDetail) where TControl : Control, new() =>
        RenderCardUriAsync<TControl>(model, providerId, mediaId, cancellationToken, options, preserveDetail, pngReady: null);

    internal async Task<string> RenderCardUriAsync<TControl>(object? model, string providerId, string mediaId,
        CancellationToken cancellationToken, ControlRenderOptions? options, bool preserveDetail, Action? pngReady) where TControl : Control, new()
    {
        ParseTaskLog.Stage(ParseTaskStage.Rendering, $"provider={providerId}, media_id={mediaId}");
        options ??= new ControlRenderOptions(RenderTheme.Auto, CardRenderSettings.Dpi);
        var protocol = pluginConfig.FileProtocol;
        if (protocol == 0)
        {
            byte[] png;
            using (ParseTaskLog.BeginStage(ParseTaskStage.Rendering))
                png = await context.RenderControlPngAsync<TControl>(model, options, cancellationToken).ConfigureAwait(false);
            pngReady?.Invoke();
            return await BuildRenderedCardUriAsync(png, providerId, mediaId, cancellationToken, preserveDetail).ConfigureAwait(false);
        }
        if (protocol is not (1 or 2)) throw new InvalidOperationException("无效的 FileProtocol。");
        string rendered;
        using (ParseTaskLog.BeginStage(ParseTaskStage.Rendering))
            rendered = await context.RenderControlPngToFileUriAsync<TControl>(model, options, cancellationToken).ConfigureAwait(false);
        var source = new Uri(rendered).LocalPath;
        try
        {
            pngReady?.Invoke();
            using var output = ParseTaskLog.BeginStage(ParseTaskStage.ProcessingCard);
            cancellationToken.ThrowIfCancellationRequested();
            var stem = CreateImagePath($"{providerId}_{mediaId}_card");
            var path = await RenderedCardCompression.SaveFileAsync(source, stem, cancellationToken, preserveDetail).ConfigureAwait(false);
            return PublishImageFile(path, protocol);
        }
        finally { File.Delete(source); }
    }

    public Task<string> BuildRenderedCardUriAsync(
        byte[] png, string providerId, string mediaId, CancellationToken cancellationToken = default) =>
        BuildRenderedCardUriAsync(png, providerId, mediaId, cancellationToken, preserveDetail: false);

    private async Task<string> BuildRenderedCardUriAsync(
        byte[] png, string providerId, string mediaId, CancellationToken cancellationToken, bool preserveDetail)
    {
        using var output = ParseTaskLog.BeginStage(ParseTaskStage.ProcessingCard);
        using var encoded = await RenderedCardCompression.TryEncodeAsync(png, cancellationToken, preserveDetail).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var prefix = $"{providerId}_{mediaId}_card";
        if (encoded is null) return await BuildImageUriAsync(png, prefix, ".png", cancellationToken).ConfigureAwait(false);
        var protocol = pluginConfig.FileProtocol;
        if (protocol == 0) return MediaUriFormatter.ToBase64Uri(encoded.Data.AsSpan());
        if (protocol is not (1 or 2)) throw new InvalidOperationException("无效的 FileProtocol。");
        return PublishImageFile(encoded.Save(CreateImagePath(prefix), cancellationToken), protocol);
    }

    private async Task<string> BuildImageUriAsync(
        byte[] bytes, string filePrefix, string extension, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var protocol = pluginConfig.FileProtocol;
        if (protocol == 0) return MediaUriFormatter.ToBase64Uri(bytes);
        if (protocol is not (1 or 2))
            throw new InvalidOperationException("FileProtocol 必须为 0（Base64）、1（File）或 2（Http）。");
        var path = CreateImagePath(filePrefix) + extension;
        await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        return PublishImageFile(path, protocol);
    }

    private static string CreateImagePath(string filePrefix) => Path.Combine(MyParserRuntime.CreateTempDirectory(),
        $"{RemoteImageFetchService.SanitizeLocalFileName(filePrefix)}_{Guid.NewGuid():N}");

    private string PublishImageFile(string path, int protocol) => protocol == 1
        ? new Uri(Path.GetFullPath(path)).AbsoluteUri
        : GetLocalVideoHttpServer().RegisterFile(path);

    public async Task<ProviderImageBuildResult> BuildProviderImageAsync(
        ProviderImageBuildRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.FilePrefix.Contains("cover", StringComparison.OrdinalIgnoreCase)
            && !pluginConfig.IsCoverEnabled(request.PlatformDisplayName))
            return new ProviderImageBuildResult(string.Empty, null);
        try
        {
            var (uri, localPath) = await NetworkRetry.ExecuteAsync(token => RemoteImageFetchService.BuildRemoteImageAsync(
                request.PlatformDisplayName,
                request.ImageUrl,
                request.Referer,
                request.FilePrefix,
                request.ConfigureRequest,
                request.MaxBytes,
                request.PersistLocalFile || pluginConfig.FileProtocol is 1 or 2,
                pluginConfig.GetHttpProxy(request.PlatformDisplayName),
                token,
                preferFileUri: pluginConfig.FileProtocol is 1 or 2),
                Math.Clamp(pluginConfig.MediaDownloadRetryCount, 0, 3), cancellationToken, "image_download").ConfigureAwait(false);
            if (pluginConfig.FileProtocol == 2 && localPath is not null)
                uri = GetLocalVideoHttpServer().RegisterFile(localPath);
            return new ProviderImageBuildResult(uri, localPath);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && NetworkRetry.IsTransient(ex))
        {
            ParseTaskLog.Warning($"图片下载失败，跳过图片: prefix={request.FilePrefix}, stage=image_download, {FailureLogDetails.Describe(ex)}");
            return new ProviderImageBuildResult(string.Empty, null);
        }
    }

    public async Task<ProviderLocalVideoSegmentResult> BuildLocalVideoSegmentAsync(
        PluginConfig config,
        ProviderLocalVideoSegmentRequest request,
        CancellationToken cancellationToken = default)
    {
        var fileSize = new FileInfo(request.LocalPath).Length;
        string videoUri;
        string uriMode;
        var registeredToHttpServer = false;
        if (config.FileProtocol == 0)
        {
            videoUri = await MediaUriFormatter.FileToBase64UriAsync(request.LocalPath, cancellationToken).ConfigureAwait(false);
            uriMode = "base64";
        }
        else if (config.FileProtocol == 2)
        {
            videoUri = GetLocalVideoHttpServer().RegisterFile(request.LocalPath);
            registeredToHttpServer = true;
            uriMode = "http";
        }
        else if (config.FileProtocol == 1)
        {
            videoUri = string.IsNullOrWhiteSpace(request.FileUri) ? new Uri(request.LocalPath).AbsoluteUri : request.FileUri;
            uriMode = "file";
        }
        else
        {
            throw new InvalidOperationException("FileProtocol 必须为 0（Base64）、1（File）或 2（Http）。");
        }

        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser {request.PlatformDisplayName} VideoSegment URI 模式：{uriMode}, {request.IdentifierName}={request.MediaId}, file_mb={fileSize / 1024d / 1024d:F2}, uri_preview={PreviewUri(videoUri)}");
        string? thumbnailUri = null;
        if (config.IsCoverEnabled(request.PlatformDisplayName))
        {
            // 内嵌或平台封面可用时无需启动外部进程；无封面时再截首帧。
            var thumbPath = await VideoThumbnailExtractor.TryExtractEmbeddedCoverAsync(request.LocalPath, cancellationToken).ConfigureAwait(false);
            if (thumbPath is not null)
            {
                if (request.PlatformDisplayName.Equals("YouTube", StringComparison.OrdinalIgnoreCase))
                    thumbPath = await VideoThumbnailExtractor.FitCoverToVideoAsync(thumbPath, request.VideoWidth, request.VideoHeight, cancellationToken).ConfigureAwait(false);
                thumbnailUri = await BuildLocalFileUriAsync(config, thumbPath, cancellationToken).ConfigureAwait(false);
            }
            else if (request.PlatformDisplayName.Equals("YouTube", StringComparison.OrdinalIgnoreCase))
            {
                // The adapter may not share the plugin's proxy or TLS setup.
                // Fetch YouTube thumbnails here and use the selected local transport.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 30)));
                try
                {
                    foreach (var url in global::MyParser.Provider.YouTube.YouTubeThumbnails.GetCandidates(
                                 request.MediaId, request.ThumbUri, request.VideoWidth, request.VideoHeight))
                    {
                        var image = await BuildProviderImageAsync(new ProviderImageBuildRequest(
                            request.PlatformDisplayName, url, null,
                            $"youtube_{request.MediaId}_video_thumbnail", PersistLocalFile: true), timeout.Token).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(image.Uri)) continue;
                        if (image.LocalPath is { } path)
                        {
                            var fitted = await VideoThumbnailExtractor.FitCoverToVideoAsync(path,
                                request.VideoWidth, request.VideoHeight, timeout.Token).ConfigureAwait(false);
                            thumbnailUri = fitted == path ? image.Uri
                                : await BuildLocalFileUriAsync(config, fitted, timeout.Token).ConfigureAwait(false);
                        }
                        else thumbnailUri = image.Uri;
                        break;
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    DiagnosticLog.Warning($"MyParser YouTube 缩略图下载失败，继续发送视频: media_id={request.MediaId}, error={ex.GetType().Name}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(request.ThumbUri)
                      && IsThumbnailReachableByAdapter(request.PlatformDisplayName, request.ThumbUri))
            {
                thumbnailUri = request.ThumbUri;
            }
            if (thumbnailUri is null
                && await VideoThumbnailExtractor.TryExtractFirstFrameAsync(config, request.LocalPath, cancellationToken).ConfigureAwait(false) is { } frame)
            {
                thumbnailUri = await BuildLocalFileUriAsync(config, frame, cancellationToken).ConfigureAwait(false);
            }
        }

        var segment = new VideoOutgoingSegment(videoUri)
        {
            ThumbnailUri = thumbnailUri,
        };
        return new ProviderLocalVideoSegmentResult(segment, uriMode, videoUri, fileSize, registeredToHttpServer);
    }

    private async Task<string> BuildLocalFileUriAsync(PluginConfig config, string path, CancellationToken cancellationToken)
    {
        return config.FileProtocol switch
        {
            0 => await MediaUriFormatter.FileToBase64UriAsync(path, cancellationToken).ConfigureAwait(false),
            2 => GetLocalVideoHttpServer().RegisterFile(path),
            _ => new Uri(path).AbsoluteUri,
        };
    }

    private static bool IsThumbnailReachableByAdapter(string platformDisplayName, string? thumbUri)
    {
        if (!IsXPlatform(platformDisplayName))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(thumbUri))
        {
            return false;
        }

        if (!Uri.TryCreate(thumbUri, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        if (uri.IsLoopback)
        {
            return true;
        }

        return IPAddress.TryParse(uri.Host, out var address)
               && (IPAddress.IsLoopback(address) || IsPrivateAddress(address));
    }

    private static bool IsXPlatform(string platformDisplayName)
    {
        return platformDisplayName.Equals("x", StringComparison.OrdinalIgnoreCase)
               || platformDisplayName.StartsWith("x (", StringComparison.OrdinalIgnoreCase)
               || platformDisplayName.StartsWith("twitter", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPrivateAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        var ipv4 = bytes.Length == 4;
        var a = ipv4 ? bytes[0] : 0;
        var b = ipv4 && bytes.Length > 1 ? bytes[1] : 0;
        return ipv4 && (a == 10
                       || a == 127
                       || (a == 172 && b is >= 16 and <= 31)
                       || (a == 192 && b == 168));
    }

    private readonly ProviderDownloadService _downloadService = new();

    public Task<(string FileUri, string LocalPath)> DownloadProviderVideoAsync(
        PluginConfig config,
        ProviderVideoDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        return _downloadService.DownloadProviderVideoAsync(config, request, cancellationToken);
    }

    public Task<ProviderLiveReplayClipDownloadResult> DownloadLiveReplayClipAsync(
        PluginConfig config,
        ProviderLiveReplayClipDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        return _downloadService.DownloadLiveReplayClipAsync(config, request, cancellationToken);
    }

    public Task<(string FileUri, string LocalPath)> DownloadMuxedProviderVideoAsync(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        return _downloadService.DownloadMuxedProviderVideoAsync(config, request, cancellationToken);
    }

    public Task<(string FileUri, string LocalPath)> DownloadProviderAudioAsync(
        PluginConfig config,
        ProviderAudioDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        return _downloadService.DownloadProviderAudioAsync(config, request, cancellationToken);
    }

    public Task<string> BuildLivePhotoVideoAsync(
        PluginConfig config,
        ProviderLivePhotoVideoRequest request,
        CancellationToken cancellationToken = default)
    {
        return _downloadService.BuildLivePhotoVideoAsync(config, request, cancellationToken);
    }

    public Task<string> MuxLoopingVideoWithAudioAsync(
        PluginConfig config,
        string videoPath,
        string? audioPath,
        CancellationToken cancellationToken = default,
        int loopCount = 3)
    {
        return _downloadService.MuxLoopingVideoWithAudioAsync(config, videoPath, audioPath, cancellationToken, loopCount);
    }

    public Task<string> CreateStillImageVideoWithAudioAsync(
        PluginConfig config,
        string imagePath,
        string audioPath,
        CancellationToken cancellationToken = default)
    {
        return _downloadService.CreateStillImageVideoWithAudioAsync(config, imagePath, audioPath, cancellationToken);
    }

    public Task<IReadOnlyList<ProviderRecordVariant>> BuildSilkRecordVariantsAsync(
        PluginConfig config,
        ProviderRecordBuildRequest request,
        CancellationToken cancellationToken = default)
    {
        return _downloadService.BuildSilkRecordVariantsAsync(config, request, cancellationToken);
    }

    public Task<string> BuildRecordUriAsync(string localPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return pluginConfig.FileProtocol switch
        {
            0 => ProviderDownloadService.BuildRecordUriAsync(localPath, cancellationToken),
            1 => Task.FromResult(new Uri(Path.GetFullPath(localPath)).AbsoluteUri),
            2 => Task.FromResult(GetLocalVideoHttpServer().RegisterFile(localPath)),
            _ => throw new InvalidOperationException("FileProtocol 必须为 0（Base64）、1（File）或 2（Http）。"),
        };
    }

    public Task<IReadOnlyList<TResult>> SelectParallelOrderedAsync<TSource, TResult>(
        IEnumerable<TSource> source,
        int maxConcurrency,
        Func<TSource, Task<TResult>> selector)
    {
        return MessageFetchConcurrency.SelectParallelOrderedAsync(source, maxConcurrency, selector);
    }

    public Bitmap? DecodeBase64ImageForRender(string uri) => MediaBitmapDecoder.DecodeBase64ImageForRender(uri);

    public Bitmap? DecodeImageFileForRender(string path) => MediaBitmapDecoder.DecodeImageFileForRender(path);

    public Bitmap? DecodeBase64ImageForRender(string uri, int maxWidth, int maxHeight) =>
        MediaBitmapDecoder.DecodeBase64ImageForRender(uri, maxWidth, maxHeight);

    public Bitmap? DecodeImageFileForRender(string path, int maxWidth, int maxHeight) =>
        MediaBitmapDecoder.DecodeImageFileForRender(path, maxWidth, maxHeight);

    public Task<long> DownloadAsync(
        HttpRangeDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        return _downloadService.DownloadAsync(pluginConfig, request, cancellationToken);
    }

    private LocalVideoHttpServer GetLocalVideoHttpServer()
    {
        lock (_localMediaHttpLock) return _localVideoHttpServer ??= new LocalVideoHttpServer();
    }

    public void Dispose()
    {
        ArticleImageReplies.Dispose();
        _localVideoHttpServer?.Dispose();
        _localVideoHttpServer = null;
    }
}
