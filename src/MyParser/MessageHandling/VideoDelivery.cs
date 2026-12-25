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
            cancellationToken.ThrowIfCancellationRequested();
            var sent = await delivery.HostServices.SendSegmentsAsync(message, [segment]).ConfigureAwait(false);
            DeliveryResponseException.EnsureAccepted(sent, "video_message");
            if (string.IsNullOrWhiteSpace(sent.MessageId))
            {
                stage = MediaDeliveryStage.Unconfirmed;
                throw new DeliveryResponseException("video_message", "视频发送没有返回消息 ID，无法确认是否送达。", unconfirmed: true);
            }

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
            if (stage == MediaDeliveryStage.Send && NetworkRetry.IsTransient(ex))
                stage = MediaDeliveryStage.Unconfirmed;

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
            cancellationToken.ThrowIfCancellationRequested();
            var sent = await delivery.HostServices.SendSegmentsAsync(message, [video]).ConfigureAwait(false);
            DeliveryResponseException.EnsureAccepted(sent, "live_replay_message");
            if (string.IsNullOrWhiteSpace(sent.MessageId))
            {
                stage = MediaDeliveryStage.Unconfirmed;
                throw new DeliveryResponseException("live_replay_message", "直播回看片段发送没有返回消息 ID，无法确认是否送达。", unconfirmed: true);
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
            if (stage == MediaDeliveryStage.Send && NetworkRetry.IsTransient(ex))
                stage = MediaDeliveryStage.Unconfirmed;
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
