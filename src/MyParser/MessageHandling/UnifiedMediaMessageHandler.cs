using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class UnifiedMediaMessageHandler : ProviderMessageHandlerBase
{
    private readonly Func<MessageEvent, string, Task>? _replyPreviewHandler;
    private readonly IProviderMediaPresentation? _presentation;
    private readonly ReplyDownloadSubscriptions _contentReplies = new();
    private readonly AudioDelivery _audio;
    private readonly VideoDelivery _video;
    private readonly VisualMediaDelivery _visual;
    private readonly CommentDelivery _comments;

    public UnifiedMediaMessageHandler(ProviderMessageHandlerContext context) : base(context)
    {
        _replyPreviewHandler = context.ReplyPreviewHandler;
        _presentation = context.Module as IProviderMediaPresentation;
        var delivery = new MediaDeliveryContext(context, ReactionPlatformName, _contentReplies);
        _audio = new AudioDelivery(context, delivery, _contentReplies);
        _video = new VideoDelivery(context, delivery);
        _visual = new VisualMediaDelivery(context, delivery, _video, _audio);
        _comments = new CommentDelivery(context, delivery, _contentReplies);
    }

    protected override Task PresentCommentsOnlyAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken) =>
        _comments.PresentOnlyAsync(message, media, cancellationToken);

    public override string ProviderId => PrimaryProvider.Id;

    protected override async Task PresentAsync(
        MessageEvent message,
        ParsedMedia media,
        bool silentProviderMismatch,
        CancellationToken cancellationToken)
    {
        var presentation = _presentation?.Describe(media, Config) ?? MediaPresentation.Default;
        var deliverVideo = Config.IsVideoDeliveryEnabled() && !presentation.PreviewOnly;
        using var preparationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hasArticleMusic = media.Kind == ParsedMediaKind.Article && presentation.SendArticleMusic;
        var hasGalleryMusic = media.Kind == ParsedMediaKind.Gallery && presentation.Gallery is not null
            && media.Assets.Any(asset => asset.Kind == MediaAssetKind.Audio);
        var videoDownload = media.Kind == ParsedMediaKind.Video && deliverVideo
            ? _video.DownloadVideoAsync(media, preparationCts.Token)
            : null;
        var audioDownload = media.Kind == ParsedMediaKind.Track || hasArticleMusic
            ? _audio.DownloadTrackAsync(media, preparationCts.Token)
            : hasGalleryMusic
                ? _visual.DownloadGalleryMusicAsync(media, preparationCts.Token)
                : null;
        var galleryDownload = media.Kind == ParsedMediaKind.Gallery
            ? _visual.PrepareGalleryAsync(media, presentation.Gallery, preparationCts.Token)
            : null;
        var prepareVoice = media.Kind == ParsedMediaKind.Track
            || hasArticleMusic
            || hasGalleryMusic && presentation.Gallery is { } gallery && gallery.ImageCount > gallery.LivePhotos.Count;
        // 按目标会话的语音策略提前编码；其他会话直接发送原音频。
        var recordPreparation = prepareVoice && audioDownload is not null && _audio.NeedsSilk(message, presentation.PreferAudioFileInQqGroups)
            ? Task.Run(async () => await _audio.PrepareTrackSegmentsAsync(message, media,
                await audioDownload.ConfigureAwait(false), preparationCts.Token).ConfigureAwait(false), preparationCts.Token)
            : null;
        try
        {
            await PresentPreparedAsync(message, media, presentation, videoDownload, audioDownload, galleryDownload, recordPreparation, preparationCts.Token).ConfigureAwait(false);
        }
        finally
        {
            await preparationCts.CancelAsync().ConfigureAwait(false);
            // Observe preparation failures even when presentation fails or is cancelled first.
            foreach (var task in new Task?[] { videoDownload, audioDownload, galleryDownload, recordPreparation })
            {
                if (task is null) continue;
                try { await task.ConfigureAwait(false); }
                catch (Exception) { /* The delivery path reports failures; preserve a presentation failure. */ }
            }
        }
    }

    private async Task PresentPreparedAsync(
        MessageEvent message,
        ParsedMedia media,
        MediaPresentation presentation,
        Task<(string FileUri, string LocalPath)>? videoDownload,
        Task<string?>? audioDownload,
        Task<VisualMediaDelivery.PreparedGalleryItem[]>? galleryDownload,
        Task<IReadOnlyList<RecordOutgoingSegment>>? recordPreparation,
        CancellationToken cancellationToken)
    {
        var coverMessageId = await _visual.SendCoverAsync(message, media, presentation, cancellationToken).ConfigureAwait(false);
        if (coverMessageId is not null)
        {
            if (presentation.Selection is { RegisterOnCover: true } coverSelection)
                RegisterMediaSelection(message, coverMessageId, coverSelection);
            _audio.RegisterAudioReply(message, coverMessageId, media, presentation.AudioReply, audioDownload);
        }

        var coverSent = coverMessageId is not null;
        using var commentsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var commentsTask = CommentDelivery.HasComments(media) ? _comments.PrepareCardAsync(media, commentsCts.Token) : null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!coverSent && presentation.Selection is { FallbackText: { } text } selection)
            {
                var sent = await ReplyAsync(message, text).ConfigureAwait(false);
                if (sent.IsSuccess && !string.IsNullOrWhiteSpace(sent.MessageId))
                    RegisterMediaSelection(message, sent.MessageId, selection);
            }

            var succeeded = true;
            switch (media.Kind)
            {
                case ParsedMediaKind.Video:
                    if (videoDownload is not null)
                    {
                        succeeded = await _video.SendVideoAsync(message, media, cancellationToken, videoDownload).ConfigureAwait(false);
                    }
                    else
                    {
                        var reason = presentation.PreviewOnly
                            ? "preview_only" : Config.DevelopmentMode ? "development_mode" : "send_video_segment_disabled";
                        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 跳过视频投递: provider={media.ProviderId}, media_id={media.MediaId}, reason={reason}");
                    }
                    var accompanyingImages = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Image).ToArray();
                    if (accompanyingImages.Length > 0)
                    {
                        await _visual.SendGalleryAsync(message, media with
                        {
                            Kind = ParsedMediaKind.Gallery,
                            Assets = accompanyingImages,
                        }, presentation, cancellationToken).ConfigureAwait(false);
                    }
                    break;
                case ParsedMediaKind.Track:
                    succeeded = await _audio.SendTrackAsync(message, media, presentation.AudioReply, cancellationToken,
                        preparedDownload: audioDownload, preparedRecords: recordPreparation,
                        preferFileInQqGroups: presentation.PreferAudioFileInQqGroups).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Article when presentation.ForwardArticleTitle is { } articleTitle:
                    succeeded = await _visual.SendArticleForwardAsync(message, media, articleTitle, cancellationToken).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Article:
                    succeeded = coverSent;
                    if (coverMessageId is not null && presentation.OriginalImages is { } originals)
                        await _visual.SendOriginalImagesAsync(message, media, coverMessageId, originals, cancellationToken).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Gallery:
                    await _visual.SendGalleryAsync(message, media, presentation, cancellationToken, galleryDownload, audioDownload, recordPreparation).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Collection:
                    if (!presentation.SuppressCollectionLinks) await SendCollectionAsync(message, media).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Live:
                    if (presentation.LiveReplayRank is { } rank)
                        succeeded = await _video.SendLiveInfoAsync(message, media, rank, cancellationToken).ConfigureAwait(false);
                    break;
            }

            if (!succeeded) return;
            if (media.Kind == ParsedMediaKind.Article && presentation.SendArticleMusic
                && !await _audio.SendTrackAsync(message, media, presentation.AudioReply, cancellationToken,
                    preparedDownload: audioDownload, preparedRecords: recordPreparation,
                    preferFileInQqGroups: presentation.PreferAudioFileInQqGroups).ConfigureAwait(false))
                return;
            cancellationToken.ThrowIfCancellationRequested();
            await ReactAsync(message, "426", ReactionPlatformName).ConfigureAwait(false);
            BotLog.Info($"MyParser {ReactionPlatformName} 媒体发送完成。");
            if (commentsTask is not null)
            {
                var commentsCard = await commentsTask.ConfigureAwait(false);
                await _comments.SendPreparedAsync(message, media, commentsCard, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await commentsCts.CancelAsync().ConfigureAwait(false);
            if (commentsTask is not null)
                try { await commentsTask.ConfigureAwait(false); } catch (Exception) { }
        }
    }

    private void RegisterMediaSelection(MessageEvent source, string messageId, SelectionPresentation selection)
    {
        var messages = _replyPreviewHandler is null ? null : BotContext.Message;
        selection.Register(source, messageId, messages, _replyPreviewHandler);
    }

    public override void Dispose()
    {
        _presentation?.DisposePresentation(ProviderId);
        _audio.Dispose();
        _contentReplies.Dispose();
        base.Dispose();
    }

    private async Task SendCollectionAsync(MessageEvent message, ParsedMedia media)
    {
        var text = ForwardFallbackSender.BuildText(media.Assets
            .Where(asset => !string.IsNullOrWhiteSpace(asset.Url))
            .Select(asset => $"{asset.Label ?? "条目"}：{asset.Url}"));
        if (text.Length > 0) await ReplyAsync(message, text).ConfigureAwait(false);
    }
}
