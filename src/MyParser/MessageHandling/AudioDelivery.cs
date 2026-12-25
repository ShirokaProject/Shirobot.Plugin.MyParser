using System.Diagnostics;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using static Shirobot.Plugin.MyParser.MessageHandling.MediaRequests;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class AudioDelivery(ProviderMessageHandlerContext context, MediaDeliveryContext delivery,
    ReplyDownloadSubscriptions contentReplies) : IDisposable
{
    private static readonly SemaphoreSlim CoverVideoGate = new(1);
    private readonly ReplyDownloadSubscriptions _audioDownloads = new();
    private VoiceFallbackSender? _voiceSender;
    private VoiceFallbackSender VoiceSender => _voiceSender ??= new VoiceFallbackSender(context.BotContext?.Message, context.HostServices, context.Config);

    public bool NeedsSilk(MessageEvent message, bool preferFileInQqGroups = false) =>
        VoiceSender.NeedsSilk(message, preferFileInQqGroups);

    public void Dispose() => _audioDownloads.Dispose();

    public void RegisterAudioReply(MessageEvent message, string messageId, ParsedMedia media, AudioReplyPresentation? options, Task<string?>? audioDownload)
    {
        if (options is null) return;
        if (!options.RefreshMissingAudio)
        {
            if (audioDownload is not null)
                _audioDownloads.Register(context.BotContext.Message, message, messageId, ReplyDownloadSubscriptions.Lifetime,
                    reply => UploadOriginalAudioAsync(reply, media, () => audioDownload, options.MissingAudioHint));
            return;
        }

        if (message.Channel.Type is not (ChannelType.Group or ChannelType.Direct)
            || !media.Assets.Any(asset => asset.Kind == MediaAssetKind.Audio)) return;
        var allowVideo = options.AllowCoverVideo && message.Channel.Type == ChannelType.Group && !string.IsNullOrWhiteSpace(media.CoverUrl);
        contentReplies.Register(context.BotContext.Message, message, messageId, ReplyDownloadSubscriptions.Lifetime,
            reply => IsCoverVideoReply(reply.GetPlainText())
                ? SendCoverAudioVideoAsync(reply, media, audioDownload)
                : UploadOriginalAudioAsync(reply, media, () => GetAudioPathAsync(media, audioDownload, MyParserRuntime.BackgroundCancellationToken)),
            text => text.Trim().Equals("mp3", StringComparison.OrdinalIgnoreCase)
                || allowVideo && IsCoverVideoReply(text));
    }

    private async Task<string?> GetAudioPathAsync(ParsedMedia media, Task<string?>? preparedAudio, CancellationToken cancellationToken)
    {
        var path = preparedAudio is null ? null : await preparedAudio.WaitAsync(cancellationToken).ConfigureAwait(false);
        return File.Exists(path) ? path : await DownloadTrackAsync(media, cancellationToken).ConfigureAwait(false);
    }

    internal static bool IsCoverVideoReply(string text) =>
        string.Equals(text.Trim(), "mp4", StringComparison.OrdinalIgnoreCase);

    private async Task SendCoverAudioVideoAsync(MessageEvent reply, ParsedMedia media, Task<string?>? preparedAudio)
    {
        if (reply.Channel.Type != ChannelType.Group) return;
        var cancellationToken = MyParserRuntime.BackgroundCancellationToken;
        if (cancellationToken.IsCancellationRequested) return;
        if (!CoverVideoGate.Wait(0))
        {
            await delivery.ReplyNoticeAsync(reply, "原声视频生成中", "正在生成其他原声 MP4。", "请稍后再试。").ConfigureAwait(false);
            return;
        }

        var stage = MediaDeliveryStage.Download;
        try
        {
            var audioPath = preparedAudio is { IsCompletedSuccessfully: true } ? preparedAudio.Result : null;
            if (!File.Exists(audioPath))
                audioPath = await DownloadTrackAsync(media, cancellationToken).ConfigureAwait(false);
            if (!File.Exists(audioPath)) throw new FileNotFoundException("没有取得原声文件。");

            var image = await delivery.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                media.ProviderName, media.CoverUrl!, media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_cover",
                PersistLocalFile: true), cancellationToken).ConfigureAwait(false);
            if (!File.Exists(image.LocalPath)) throw new FileNotFoundException("没有取得原声封面。");

            stage = MediaDeliveryStage.Prepare;
            var path = await delivery.HostServices.CreateStillImageVideoWithAudioAsync(delivery.Config, image.LocalPath!, audioPath!,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            stage = MediaDeliveryStage.Upload;
            await delivery.HostServices.UploadLocalVideoFileAsync(delivery.Config, reply, path, media.ProviderName, media.MediaId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {media.ProviderName} 原声 MP4 投递失败: media_id={media.MediaId}, error={ex.Message}");
            if (cancellationToken.IsCancellationRequested) return;
            await delivery.ReportFailureAsync(reply, ProviderFailureKind.MediaDelivery,
                new MediaDeliveryFailure(stage, ex), $"media_id={media.MediaId}").ConfigureAwait(false);
        }
        finally
        {
            CoverVideoGate.Release();
        }
    }

    private async Task UploadOriginalAudioAsync(MessageEvent reply, ParsedMedia media, Func<Task<string?>> pathProvider,
        string? missingAudioHint = null)
    {
        string? path = null;
        try
        {
            path = await pathProvider().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(path)) throw new FileNotFoundException("音频还没有下载完成。");
            await delivery.HostServices.UploadLocalFileAsync(delivery.Config, reply, path,
                media.ProviderName, media.MediaId, preferBase64: delivery.Config.FileProtocol == 0).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (MyParserRuntime.BackgroundCancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            BotLog.Warning($"MyParser {media.ProviderName} 原音频上传失败: media_id={media.MediaId}, error={error.Message}");
            var (title, description, hint) = File.Exists(path)
                ? ("音频文件上传失败", "已取得音频文件，但文件上传未完成。", "请稍后重试。")
                : missingAudioHint is not null
                    ? ("音频缓存已过期", "未找到可用的歌曲音频缓存。", missingAudioHint)
                    : ("未取得音频文件", "音频文件尚未准备好或缓存已失效。", "请重新解析后再回复 mp3。");
            await delivery.ReplyNoticeAsync(reply, title, description, hint).ConfigureAwait(false);
        }
    }

    public async Task<string?> DownloadTrackAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        var audio = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Audio);
        if (audio is null) return null;
        var request = new ProviderAudioDownloadRequest(
            media.ProviderId, media.ProviderName, media.MediaId,
            audio.CacheKey ?? $"{media.ProviderId}:{media.MediaId}", audio.Url,
            audio.DownloadDirectory, audio.FileNamePrefix ?? media.Title ?? media.MediaId,
            audio.FileExtension, CreateRequestFactory(audio), "media_id");
        var (_, localPath) = await delivery.HostServices.DownloadProviderAudioAsync(delivery.Config, request, cancellationToken).ConfigureAwait(false);
        return localPath;
    }

    /// <summary>提前编码 Silk 语音（QQ）。</summary>
    public async Task<IReadOnlyList<RecordOutgoingSegment>> PrepareTrackSegmentsAsync(
        MessageEvent message, ParsedMedia media, string? localPath, CancellationToken cancellationToken)
    {
        if (localPath is null) throw new InvalidOperationException("音频下载未生成本地文件。");
        var timer = Stopwatch.StartNew();
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser Silk 语音准备开始: media_id={media.MediaId}");
        var records = await VoiceSender.EncodeSilkAsync(message, CreateVoicePackage(media, localPath), cancellationToken).ConfigureAwait(false);
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser Silk 语音准备完成: media_id={media.MediaId}, elapsed_ms={timer.ElapsedMilliseconds}");
        return records;
    }

    private static VoicePackage CreateVoicePackage(ParsedMedia media, string localPath,
        Task<IReadOnlyList<RecordOutgoingSegment>>? preparedSilk = null, Action<string>? onVoiceSent = null)
    {
        var audio = media.Assets.First(asset => asset.Kind == MediaAssetKind.Audio);
        return new VoicePackage(media.ProviderId, media.ProviderName, media.MediaId, localPath,
            audio.FileNamePrefix ?? media.Title ?? media.MediaId, preparedSilk, onVoiceSent);
    }

    /// <summary>按会话支持的格式发送语音，失败后上传原音频文件。</summary>
    public async Task<bool> SendTrackAsync(MessageEvent message, ParsedMedia media, AudioReplyPresentation? audioReply, CancellationToken cancellationToken,
        string? existingPath = null, Task<string?>? preparedDownload = null,
        Task<IReadOnlyList<RecordOutgoingSegment>>? preparedRecords = null, bool preferFileInQqGroups = false)
    {
        var audio = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Audio);
        if (audio is null) return true;

        var stage = MediaDeliveryStage.Download;
        TaskCompletionSource<bool>? musicCardGate = null;
        if (media.Kind == ParsedMediaKind.Track && media.ProviderId == "neteasecloudmusic"
            && string.Equals(message.Platform, "qq", StringComparison.OrdinalIgnoreCase)
            && context.Config.SendNetEaseCloudMusicQqCard
            && !string.IsNullOrWhiteSpace(context.Config.MusicCardSignUrl))
        {
            musicCardGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = musicCardGate;
            var backgroundToken = MyParserRuntime.BackgroundCancellationToken;
            _ = context.HostServices.RunLoggedBackgroundAsync("QQ 音乐卡发送",
                () => TrySendMusicCardAsync(message, media, audio.Url, gate, backgroundToken));
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var localAudioPath = existingPath ?? await (preparedDownload ?? DownloadTrackAsync(media, cancellationToken)).ConfigureAwait(false)
                ?? throw new InvalidOperationException("音频下载未生成本地文件。");
            Action<string>? onVoiceSent = audioReply is null ? null
                : messageId => RegisterAudioReply(message, messageId, media, audioReply, Task.FromResult<string?>(localAudioPath));
            stage = MediaDeliveryStage.AudioDelivery;
            var level = await VoiceSender.SendAsync(message, CreateVoicePackage(media, localAudioPath, preparedRecords, onVoiceSent),
                cancellationToken, preferFileInQqGroups).ConfigureAwait(false);
            ParseTaskLog.Success($"音频已投递: provider={media.ProviderId}, stage=send, format={level}");
            if (level == VoiceDeliveryLevel.File) await delivery.ReactAsync(message, "426").ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ParseTaskLog.Warning($"音频投递失败: provider={media.ProviderId}, media_id={media.MediaId}, stage={stage}, error={ex.Message}");
            await delivery.ReportFailureAsync(message, ProviderFailureKind.MediaDelivery,
                ex as MediaDeliveryFailure ?? new MediaDeliveryFailure(stage, ex), $"media_id={media.MediaId}").ConfigureAwait(false);
            await delivery.ReactAsync(message, "9").ConfigureAwait(false);
            return false;
        }
        finally
        {
            // Audio finishes first; the card request runs concurrently and sends after this gate opens.
            musicCardGate?.TrySetResult(!cancellationToken.IsCancellationRequested);
        }
    }

    private async Task TrySendMusicCardAsync(MessageEvent message, ParsedMedia media, string audioUrl,
        TaskCompletionSource<bool> audioFinished, CancellationToken cancellationToken)
    {
        string card;
        try
        {
            card = await QqMusicCardSender.RequestCardAsync(message, media, audioUrl, context.Config, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch (Exception cardError)
        {
            LogMusicCardFailure(media, cardError);
            return;
        }

        try
        {
            if (!await audioFinished.Task.ConfigureAwait(false)) return;
            await QqMusicCardSender.SendCardAsync(context.HostServices, message, card, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception cardError)
        {
            LogMusicCardFailure(media, cardError);
        }
    }

    private static void LogMusicCardFailure(ParsedMedia media, Exception cardError)
    {
        var reason = cardError switch
        {
            HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
            TaskCanceledException { InnerException: TimeoutException } => "签名请求超时（90 秒）",
            OperationCanceledException => "签名请求超时",
            InvalidOperationException ex => ex.Message,
            _ => cardError.GetType().Name,
        };
        BotLog.Warning($"MyParser QQ 音乐卡发送失败（不影响音频投递）: media_id={media.MediaId}, error={reason}");
    }
}
