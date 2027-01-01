using System.Net;
using System.Net.Sockets;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using static Shirobot.Plugin.MyParser.MessageHandling.MediaRequests;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class VideoDelivery(ProviderMessageHandlerContext context, MediaDeliveryContext delivery)
{
    public async Task<(string FileUri, string LocalPath)> DownloadVideoAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        var videos = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Video).ToArray();
        var audios = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Audio).ToArray();
        if (videos.Length == 0)
            throw new InvalidOperationException("解析结果标记为视频，但没有可下载的视频流。");
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 视频投递开始: provider={media.ProviderId}, media_id={media.MediaId}");
        if (context.PrimaryProvider is IParseProviderWithParser parserProvider
            && parserProvider.ParserObject is IVideoDownloadGate downloadGate)
        {
            downloadGate.EnsureVideoDownloadAllowed();
        }

        if (audios.Length > 0)
        {
            var request = new ProviderMuxedVideoDownloadRequest(
                media.ProviderId,
                media.ProviderName,
                media.MediaId,
                videos[0].CacheKey ?? $"{media.ProviderId}:{media.MediaId}",
                media.Title,
                videos[0].DownloadDirectory,
                videos.Select(ToMuxedStream).ToArray(),
                audios.Select(ToMuxedStream).ToArray(),
                CreateRequestFactory(videos[0]),
                "media_id");
            return await delivery.HostServices.DownloadMuxedProviderVideoAsync(delivery.Config, request, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var selected = videos[0];
            var request = new ProviderVideoDownloadRequest(
                media.ProviderId,
                media.ProviderName,
                media.MediaId,
                selected.CacheKey ?? $"{media.ProviderId}:{media.MediaId}",
                videos.SelectMany(asset => string.IsNullOrWhiteSpace(asset.Url) ? asset.BackupUrls : new[] { asset.Url }.Concat(asset.BackupUrls))
                    .Distinct(StringComparer.Ordinal).ToArray(),
                selected.DownloadDirectory,
                selected.FileNamePrefix ?? media.ProviderId,
                selected.FileExtension,
                CreateRequestFactory(selected),
                ProviderVideoValidationKind.Mp4,
                "media_id");
            return await delivery.HostServices.DownloadProviderVideoAsync(delivery.Config, request, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> SendVideoAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken,
        Task<(string FileUri, string LocalPath)>? preparedDownload = null)
    {
        string? localPath = null;
        var stage = MediaDeliveryStage.Download;

        try
        {
            var (fileUri, downloadedPath) = await (preparedDownload ?? DownloadVideoAsync(media, cancellationToken)).ConfigureAwait(false);
            localPath = downloadedPath;

            cancellationToken.ThrowIfCancellationRequested();
            stage = MediaDeliveryStage.Prepare;
            var video = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Video);
            var segment = await PrepareVideoAsync(message,
                new ProviderLocalVideoSegmentRequest(media.ProviderName, media.MediaId, localPath, fileUri, media.CoverUrl)
                {
                    VideoWidth = video?.Width ?? 0,
                    VideoHeight = video?.Height ?? 0,
                },
                cancellationToken).ConfigureAwait(false);

            stage = MediaDeliveryStage.Send;
            await SendWithConfirmationAsync(message, segment, "video_message", cancellationToken).ConfigureAwait(false);

            ParseTaskLog.Success($"视频已发送: provider={media.ProviderId}, stage=send");
            if (delivery.Config.IsVideoFileUploadEnabled() && !delivery.Config.UploadVideoAsFileOnlyOnVideoSendFailure)
            {
                stage = MediaDeliveryStage.Upload;
                await delivery.HostServices.UploadLocalVideoFileAsync(delivery.Config, message, localPath, media.ProviderName, media.MediaId).ConfigureAwait(false);
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ex is IProviderClassifiedException { FailureKind: ProviderFailureKind.AuthenticationRequired })
            {
                throw;
            }
            if (stage == MediaDeliveryStage.Send && IsUnconfirmedSend(ex))
            {
                LogUnconfirmedSend(message, media, "video_message", ex);
                return false;
            }

            var fallbackUploadFailed = false;
            if (stage is MediaDeliveryStage.Prepare or MediaDeliveryStage.Send
                && delivery.Config.IsVideoFileUploadEnabled() && !string.IsNullOrWhiteSpace(localPath))
            {
                ParseTaskLog.Warning($"视频投递失败，尝试文件上传: provider={media.ProviderId}, media_id={media.MediaId}, stage={stage}, {FailureLogDetails.Describe(ex)}");
                if (await TryUploadFallbackAsync(message, media, localPath, "视频", acknowledge: true, cancellationToken).ConfigureAwait(false))
                    return true;
                fallbackUploadFailed = true;
            }

            await delivery.ReportFailureAsync(message, ProviderFailureKind.MediaDelivery,
                new MediaDeliveryFailure(stage, ex, fallbackUploadFailed), $"media_id={media.MediaId}").ConfigureAwait(false);
            await delivery.ReactAsync(message, "9").ConfigureAwait(false);
            return false;
        }
    }

    private async Task<VideoSegment> PrepareVideoAsync(MessageEvent message, ProviderLocalVideoSegmentRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A standalone QQ media upload consumes a stream and ignores ThumbnailUri. Forwarded
        // videos and URI-based adapters still need the configured transport and thumbnail.
        if (delivery.Config.FileProtocol is 0 or 1 or 2 && context.BotContext is { } bot
            && ProviderMessageSender.CanStreamLocalMedia(bot, message, request.LocalPath))
            return new VideoSegment(new Uri(Path.GetFullPath(request.LocalPath)).AbsoluteUri);

        var prepared = await delivery.HostServices.BuildLocalVideoSegmentAsync(delivery.Config, request, cancellationToken)
            .ConfigureAwait(false);
        return prepared.Segment;
    }

    public async Task<bool> SendLiveInfoAsync(MessageEvent message, ParsedMedia media, Func<ProviderLiveReplayStream, int> rank,
        CancellationToken cancellationToken)
    {
        var streams = media.Assets.Where(asset => asset.Kind == MediaAssetKind.LiveStream).ToArray();
        if (streams.Length == 0)
        {
            return true;
        }

        string? localPath = null;
        var stage = MediaDeliveryStage.LiveClip;

        try
        {
            var replayStreams = streams.Select(asset => new ProviderLiveReplayStream(
                asset.Protocol, asset.Format, asset.Codec, asset.QualityId, asset.CdnIndex, asset.Url)).ToArray();
            var selected = streams[0];
            var request = new ProviderLiveReplayClipDownloadRequest(
                media.ProviderId, media.ProviderName, media.MediaId, selected.DownloadDirectory, replayStreams,
                CreateRequestFactory(selected), CreateRequestFactory(selected), rank, "room_id");
            var clip = await delivery.HostServices.DownloadLiveReplayClipAsync(delivery.Config, request, cancellationToken).ConfigureAwait(false);
            localPath = clip.LocalPath;
            stage = MediaDeliveryStage.Prepare;
            var video = await PrepareVideoAsync(message,
                new ProviderLocalVideoSegmentRequest(media.ProviderName, media.MediaId, clip.LocalPath, clip.FileUri, media.CoverUrl, "room_id"),
                cancellationToken).ConfigureAwait(false);

            stage = MediaDeliveryStage.Send;
            await SendWithConfirmationAsync(message, video, "live_replay_message", cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stage == MediaDeliveryStage.Send && IsUnconfirmedSend(ex))
            {
                LogUnconfirmedSend(message, media, "live_replay_message", ex);
                return false;
            }
            var fallbackUploadFailed = false;
            if (stage is MediaDeliveryStage.Prepare or MediaDeliveryStage.Send
                && delivery.Config.IsVideoFileUploadEnabled() && !string.IsNullOrWhiteSpace(localPath))
            {
                ParseTaskLog.Warning($"直播片段投递失败，尝试文件上传: provider={media.ProviderId}, room_id={media.MediaId}, stage={stage}, {FailureLogDetails.Describe(ex)}");
                if (await TryUploadFallbackAsync(message, media, localPath, "直播回看片段", acknowledge: false, cancellationToken).ConfigureAwait(false))
                    return true;
                fallbackUploadFailed = true;
            }

            await delivery.ReportFailureAsync(message, ProviderFailureKind.MediaDelivery,
                new MediaDeliveryFailure(stage, ex, fallbackUploadFailed), $"room_id={media.MediaId}; feature=live-replay").ConfigureAwait(false);
            await delivery.ReactAsync(message, "9").ConfigureAwait(false);
            return false;
        }
    }

    private async Task SendWithConfirmationAsync(MessageEvent message, VideoSegment video, string operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sent = await delivery.HostServices.SendSegmentsAsync(message, [video]).ConfigureAwait(false);
        DeliveryResponseException.EnsureAccepted(sent, operation);
        if (string.IsNullOrWhiteSpace(sent.MessageId))
            throw new DeliveryResponseException(operation, "适配器返回成功状态，但消息 ID 为空。", unconfirmed: true);
    }

    private static bool IsUnconfirmedSend(Exception exception)
    {
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case DeliveryResponseException response:
                    return response.IsUnconfirmed;
                case TimeoutException or TaskCanceledException:
                case HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout }:
                case HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse }:
                case HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse }:
                case SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.ConnectionReset or SocketError.ConnectionAborted }:
                    return true;
            }
        }
        return false;
    }

    private static void LogUnconfirmedSend(MessageEvent message, ParsedMedia media, string operation, Exception exception)
    {
        var diagnosticId = FailureLogDetails.CreateDiagnosticId();
        ParseTaskLog.Fail($"diagnostic_id={diagnosticId}, result=unconfirmed");
        ParseTaskLog.Warning($"媒体发送结果未确认: diagnostic_id={diagnosticId}, " +
            $"provider={media.ProviderId}, media_id={media.MediaId}, instance={message.InstanceId}, " +
            $"source_message_id={message.MessageId}, channel={message.Channel.Type}:{message.Channel.Id}, " +
            $"delivery_stage=Unconfirmed, send_operation={operation}, {FailureLogDetails.Describe(exception, includeStack: true)}");
    }

    private async Task<bool> TryUploadFallbackAsync(MessageEvent message, ParsedMedia media, string localPath,
        string mediaLabel, bool acknowledge, CancellationToken cancellationToken)
    {
        try
        {
            await delivery.HostServices.UploadLocalVideoFileAsync(
                delivery.Config, message, localPath, media.ProviderName, media.MediaId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ParseTaskLog.Error($"{mediaLabel}回退上传失败: provider={media.ProviderId}, media_id={media.MediaId}, stage=upload, attempt=fallback, {FailureLogDetails.Describe(ex)}");
            return false;
        }

        try
        {
            var notice = await delivery.ReplyAsync(message, $"{mediaLabel}已尝试改用文件上传，请查看会话中的文件。").ConfigureAwait(false);
            DeliveryResponseException.EnsureAccepted(notice, "fallback_notice");
            if (acknowledge) await delivery.ReactAsync(message, "426").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ParseTaskLog.Warning($"文件上传结果提示发送失败: provider={media.ProviderId}, media_id={media.MediaId}, stage=notify, {FailureLogDetails.Describe(ex)}");
        }
        return true;
    }
}
