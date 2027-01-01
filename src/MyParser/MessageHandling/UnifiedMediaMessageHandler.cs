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
    private readonly ArticleDelivery _articles;
    private readonly CommentDelivery _comments;

    public UnifiedMediaMessageHandler(ProviderMessageHandlerContext context) : base(context)
    {
        _replyPreviewHandler = context.ReplyPreviewHandler;
        _presentation = context.Module as IProviderMediaPresentation;
        _contentReplies.TaskManager = (context.HostServices as ProviderHostServices)?.TaskManager;
        var delivery = new MediaDeliveryContext(context, ReactionPlatformName, _contentReplies);
        _audio = new AudioDelivery(context, delivery, _contentReplies);
        _video = new VideoDelivery(context, delivery);
        _visual = new VisualMediaDelivery(context, delivery, _audio);
        _articles = new ArticleDelivery(context.CardRenderer as IProviderArticleCardRenderer, delivery, _video);
        _comments = new CommentDelivery(context, delivery, _contentReplies);
    }

    protected override Task PresentCommentsOnlyAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken)
    {
        if (Config.DevelopmentMode) LogDevelopmentDownloadLinks(media);
        return _comments.PresentOnlyAsync(message, media, cancellationToken);
    }

    public override string ProviderId => PrimaryProvider.Id;

    protected override async Task PresentAsync(
        MessageEvent message,
        ParsedMedia media,
        bool silentProviderMismatch,
        CancellationToken cancellationToken)
    {
        var presentation = _presentation?.Describe(media, Config) ?? MediaPresentation.Default;
        // 开发模式必须在启动任何媒体预下载、编码或原文件回复订阅之前返回。
        if (Config.DevelopmentMode)
        {
            LogDevelopmentDownloadLinks(media);
            if (media.Kind == ParsedMediaKind.Article || presentation.FullPostCard)
                await _articles.SendAsync(message, media, cancellationToken, previewOnly: true).ConfigureAwait(false);
            else
                await _visual.SendCoverAsync(message, media, presentation, cancellationToken, previewOnly: true).ConfigureAwait(false);
            await ReactAsync(message, "426", ReactionPlatformName).ConfigureAwait(false);
            return;
        }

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
            && (!presentation.FullPostCard || presentation.Gallery?.LivePhotos.Count > 0)
            ? _visual.PrepareGalleryAsync(media, presentation.Gallery, preparationCts.Token, livePhotosOnly: presentation.FullPostCard)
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
            await PresentPreparedAsync(message, media, presentation, videoDownload, audioDownload, galleryDownload, recordPreparation,
                preparationCts.Token).ConfigureAwait(false);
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

    private static void LogDevelopmentDownloadLinks(ParsedMedia media)
    {
        var logged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in media.Assets)
        {
            Log(asset.Kind.ToString(), asset.Url);
            foreach (var backup in asset.BackupUrls) Log($"{asset.Kind}/备用", backup);
        }
        foreach (var block in media.Content.Where(block => block.Kind is MediaContentKind.Image or MediaContentKind.Video))
            Log($"正文/{block.Kind}", block.Url);
        Log("配乐", media.MusicUrl);
        foreach (var attribute in media.Attributes.Where(pair => pair.Key.StartsWith("gallery_live_photo_", StringComparison.Ordinal)))
            Log("Live Photo", attribute.Value);

        void Log(string kind, string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !logged.Add(url)) return;
            ParseTaskLog.Info($"MyParser 开发模式待下载链接（已跳过）: provider={media.ProviderId}, media_id={media.MediaId}, kind={kind}, url={url}");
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
        var coverMessageId = media.Kind == ParsedMediaKind.Article || presentation.FullPostCard ? null
            : await _visual.SendCoverAsync(message, media, presentation, cancellationToken).ConfigureAwait(false);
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
                case ParsedMediaKind.Article:
                    await _articles.SendAsync(message, media, cancellationToken).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Other when presentation.FullPostCard:
                    await _articles.SendAsync(message, media, cancellationToken, preferCard: true).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Dynamic:
                    succeeded = coverSent;
                    if (coverMessageId is not null && presentation.OriginalImages is { } originals)
                        await _visual.SendOriginalImagesAsync(message, media, coverMessageId, originals, cancellationToken).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Gallery:
                    if (presentation.FullPostCard)
                        await _articles.SendAsync(message, media, cancellationToken, preferCard: true).ConfigureAwait(false);
                    if (!presentation.FullPostCard || galleryDownload is not null)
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
