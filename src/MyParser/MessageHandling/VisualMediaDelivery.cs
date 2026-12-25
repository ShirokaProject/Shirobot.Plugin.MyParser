using System.Diagnostics;
using ShiroBot.Model.QQ;
using Shirobot.Plugin.MyParser.CardRendering;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using static Shirobot.Plugin.MyParser.MessageHandling.MediaRequests;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class VisualMediaDelivery(ProviderMessageHandlerContext context, MediaDeliveryContext delivery,
    VideoDelivery videoDelivery, AudioDelivery audioDelivery)
{
    private readonly ProviderMediaCardRenderer _cardRenderer = new(context.HostServices);
    private ForwardFallbackSender ForwardSender => delivery.ForwardSender;

    /// <summary>发送封面卡片，返回卡片消息 ID；没有可发送的卡片时返回 null。</summary>
    public async Task<string?> SendCoverAsync(MessageEvent message, ParsedMedia media, MediaPresentation presentation,
        CancellationToken cancellationToken, bool previewOnly = false)
    {
        if (!previewOnly && (!delivery.Config.IsCoverEnabled(media.ProviderId) || presentation.CoverMode == CoverMode.Skip))
            return null;
        var isForwardedArticle = presentation.ForwardArticleTitle is not null;
        if (!previewOnly && isForwardedArticle && !ForwardSender.CanForwardArticleContent(message, media.Content)
            && !ForwardSender.CanForwardArticlePages(message))
            return null;
        if (!previewOnly && string.IsNullOrWhiteSpace(media.CoverUrl) && media.Kind != ParsedMediaKind.Live
            && presentation.CoverMode != CoverMode.RenderWithoutImage)
            return null;

        var purpose = !previewOnly && media.Kind == ParsedMediaKind.Article && !isForwardedArticle && !presentation.UseMainCard
            ? ProviderCardPurpose.Article : ProviderCardPurpose.Main;
        if (purpose == ProviderCardPurpose.Article && context.CardRenderer is IArticleCardRenderer article)
        {
            return await ForwardSender.SendArticleImagesAsync(message, RenderPagesAsync, media.Title, media.MediaId, cancellationToken)
                .ConfigureAwait(false);

            async Task<IReadOnlyList<string>> RenderPagesAsync(bool paginate, CancellationToken token)
            {
                try
                {
                    return await article.RenderArticleAsync(media, paginate, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ParseTaskLog.Warning($"文章卡片渲染失败: provider={media.ProviderId}, media_id={media.MediaId}, stage=render_article, {FailureLogDetails.Describe(ex)}");
                    var fallback = await _cardRenderer.RenderAsync(media, token).ConfigureAwait(false);
                    return string.IsNullOrWhiteSpace(fallback) ? [] : [fallback];
                }
            }
        }

        var uri = await RenderCardAsync(media, purpose, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(uri)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var image = new ImageSegment(uri);
        var sent = !previewOnly && presentation.CoverCaption is { } caption
            ? await delivery.HostServices.SendSegmentsAsync(message, [image, new TextSegment(caption)]).ConfigureAwait(false)
            : await delivery.HostServices.SendImageAsync(message, image).ConfigureAwait(false);
        return MediaDeliveryFailure.EnsureImageSent(sent);
    }

    private async Task<string?> RenderCardAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken)
    {
        if (context.CardRenderer is not null)
        {
            try
            {
                var custom = await context.CardRenderer.RenderAsync(media, purpose, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(custom)) return custom;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
            ParseTaskLog.Warning($"平台专属卡片渲染失败，改用通用卡片: provider={media.ProviderId}, media_id={media.MediaId}, stage=render_card, {FailureLogDetails.Describe(ex)}");
            }
        }

        return await _cardRenderer.RenderAsync(media, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SendArticleForwardAsync(MessageEvent message, ParsedMedia media, string defaultArticleTitle, CancellationToken cancellationToken)
    {
        if (media.Content.Count == 0) return false;

        var title = string.IsNullOrWhiteSpace(media.Title) ? defaultArticleTitle : TextPreviewFormatter.TrimLine(media.Title, 48);
        if (!ForwardSender.CanForwardArticleContent(message, media.Content))
            return await SendPreviewAsync(forwardSinglePage: true).ConfigureAwait(false);

        using var gate = new SemaphoreSlim(4);
        var nodes = await Task.WhenAll(media.Content.Select(async (block, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var segments = new List<MessageSegment>();
                if (block.Kind == MediaContentKind.Image && !string.IsNullOrWhiteSpace(block.Url))
                {
                    var image = await delivery.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                        media.ProviderName, block.Url, media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_article_{index}",
                        request => ApplyHeaders(request, GetImageHeaders(media)), PersistLocalFile: false), cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(image.Uri)) segments.Add(new ImageSegment(image.Uri));
                    else segments.Add(new TextSegment($"图片：{block.Url}"));
                    if (!string.IsNullOrWhiteSpace(block.Caption)) segments.Add(new TextSegment(block.Caption));
                }
                else if (block.Kind == MediaContentKind.Video && !string.IsNullOrWhiteSpace(block.Url))
                {
                    var video = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Video && asset.Url == block.Url);
                    if (video is not null && delivery.Config.IsVideoDeliveryEnabled())
                    {
                        var (fileUri, path) = await videoDelivery.DownloadVideoAsync(media with { Kind = ParsedMediaKind.Video, Assets = [video] }, cancellationToken).ConfigureAwait(false);
                        var local = await delivery.HostServices.BuildLocalVideoSegmentAsync(delivery.Config,
                            new ProviderLocalVideoSegmentRequest(media.ProviderName, $"{media.MediaId}_{index}", path, fileUri, media.CoverUrl),
                            cancellationToken).ConfigureAwait(false);
                        segments.Add(local.Segment);
                    }
                    else segments.Add(new TextSegment($"正文视频：{block.Url}"));
                }
                else if (!string.IsNullOrWhiteSpace(block.Text))
                {
                    segments.Add(new TextSegment(block.Kind == MediaContentKind.Heading ? $"【{block.Text}】" : block.Text));
                }
                return new OutgoingForwardedMessage(message.Sender.Id,
                    string.IsNullOrWhiteSpace(media.AuthorName) ? media.ProviderName : media.AuthorName, segments);
            }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        var content = nodes.Where(node => node.Segments.Count > 0).ToArray();
        if (content.Length == 0) return false;
        cancellationToken.ThrowIfCancellationRequested();
        var preview = media.Content.Where(block => !string.IsNullOrWhiteSpace(block.Text)).Take(3)
            .Select(block => TextPreviewFormatter.TrimLine(block.Text!, 48)).ToArray();
        var forwarded = await ForwardSender.TrySendForwardAsync(message, new ForwardPackage(content, title)
        {
            Preview = preview, Summary = $"共 {content.Length} 条", Prompt = defaultArticleTitle,
            ProviderId = media.ProviderId, MediaId = media.MediaId,
        }).ConfigureAwait(false);
        return forwarded is not null || await SendPreviewAsync().ConfigureAwait(false);

        async Task<bool> SendPreviewAsync(bool forwardSinglePage = false)
        {
            var id = await ForwardSender.SendArticleImagesAsync(message, RenderArticleAsync, title,
                media.MediaId, cancellationToken, forwardSinglePage).ConfigureAwait(false);
            if (id is null) throw MediaDeliveryFailure.Image();
            return true;
        }

        async Task<IReadOnlyList<string>> RenderArticleAsync(bool paginate, CancellationToken token)
        {
            if (context.CardRenderer is IArticleCardRenderer article)
                return await article.RenderArticleAsync(media, paginate, token).ConfigureAwait(false);

            var uri = context.CardRenderer is null ? null
                : await context.CardRenderer.RenderAsync(media, ProviderCardPurpose.Article, token).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(uri) ? [] : [uri];
        }
    }

    public async Task SendOriginalImagesAsync(MessageEvent message, ParsedMedia media, string cardMessageId,
        OriginalImagesPresentation options, CancellationToken cancellationToken)
    {
        var urls = media.Content.Where(block => block.Kind == MediaContentKind.Image && !string.IsNullOrWhiteSpace(block.Url))
            .Select(block => block.Url!).Distinct(StringComparer.Ordinal).Take(MediaDeliveryLimits.MaxForwardNodes).ToArray();
        if (urls.Length == 0) return;
        using var gate = new SemaphoreSlim(4);
        var senderName = string.IsNullOrWhiteSpace(media.AuthorName) ? media.ProviderName : media.AuthorName!;
        var nodes = await Task.WhenAll(urls.Select(async (url, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var image = await delivery.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                    media.ProviderName, url, media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_original_{index:D2}",
                    request => ApplyHeaders(request, GetImageHeaders(media)), PersistLocalFile: false), cancellationToken).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(image.Uri)
                    ? null
                    : new OutgoingForwardedMessage(message.Sender.Id, senderName, [new ImageSegment(image.Uri)]);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ParseTaskLog.Warning($"动态原图下载失败: media_id={media.MediaId}, index={index}, stage=image_download, {FailureLogDetails.Describe(ex)}");
                return null;
            }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        var content = nodes.OfType<OutgoingForwardedMessage>().ToArray();
        if (content.Length == 0) return;
        cancellationToken.ThrowIfCancellationRequested();
        await ForwardSender.SendAsync(message, new ForwardPackage(content, $"{senderName} 的动态原图")
        {
            Preview = content.Take(4).Select((_, index) => $"图片 {index + 1}").ToArray(),
            Summary = $"共 {content.Length} 张", Prompt = options.Prompt,
            ProviderId = media.ProviderId, MediaId = media.MediaId,
            Platform = options.Platform,
            ReplyAnchorMessageId = cardMessageId,
            ReplyOnDemand = true,
        }, cancellationToken).ConfigureAwait(false);
    }

    public sealed record PreparedGalleryItem(string? ImageUri, string? ImagePath, string? VideoPath, int LoopCount);

    public async Task<string?> DownloadGalleryMusicAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        try { return await audioDelivery.DownloadTrackAsync(media, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {media.ProviderName} 图文音乐预下载失败: media_id={media.MediaId}, error={ex.Message}");
            return null;
        }
    }

    public async Task<PreparedGalleryItem[]> PrepareGalleryAsync(ParsedMedia media, GalleryPresentation? gallery, CancellationToken cancellationToken)
    {
        var images = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Image).Take(MediaDeliveryLimits.MaxForwardNodes).ToArray();
        using var slots = new SemaphoreSlim(4);
        var tasks = images.Select(async (image, index) =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var livePhoto = gallery?.LivePhotos.GetValueOrDefault(index);
                var imageTask = delivery.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                    media.ProviderName, image.Url, media.SourceUrl, $"{image.FileNamePrefix ?? "image"}_{media.MediaId}_{index + 1:D2}",
                    request => ApplyHeaders(request, image.RequestHeaders), PersistLocalFile: livePhoto is not null), cancellationToken);
                var videoTask = livePhoto is not null
                    ? DownloadGalleryLivePhotoAsync(media, image, livePhoto.Url, index, cancellationToken)
                    : Task.FromResult<string?>(null);
                await Task.WhenAll(imageTask, videoTask).ConfigureAwait(false);
                var result = await imageTask.ConfigureAwait(false);
                return new PreparedGalleryItem(result.Uri, result.LocalPath, await videoTask.ConfigureAwait(false), livePhoto?.LoopCount ?? 1);
            }
            finally { slots.Release(); }
        }).ToArray();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<string?> DownloadGalleryLivePhotoAsync(ParsedMedia media, MediaAsset image, string url, int index,
        CancellationToken cancellationToken)
    {
        try
        {
            var audio = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Audio);
            var request = new ProviderVideoDownloadRequest(media.ProviderId, $"{media.ProviderName} Live Photo",
                $"{media.MediaId}_{index + 1:D2}", $"{media.ProviderId}-live-photo:{media.MediaId}:{index}",
                [url], image.DownloadDirectory ?? audio?.DownloadDirectory ?? string.Empty, $"{media.ProviderId}_live_photo", "mp4",
                CreateRequestFactory(image), ProviderVideoValidationKind.Mp4, "live_photo_id");
            var (_, path) = await delivery.HostServices.DownloadProviderVideoAsync(delivery.Config, request, cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser Live Photo 下载失败，回退图片: media_id={media.MediaId}, index={index}, error={ex.Message}");
            return null;
        }
    }

    public async Task SendGalleryAsync(MessageEvent message, ParsedMedia media, MediaPresentation presentation, CancellationToken cancellationToken,
        Task<PreparedGalleryItem[]>? preparedGallery = null, Task<string?>? preparedMusic = null,
        Task<IReadOnlyList<RecordOutgoingSegment>>? preparedRecords = null)
    {
        var images = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Image).ToArray();
        var galleryMessages = new List<OutgoingForwardedMessage>();
        var senderId = message.Sender.Id;
        var senderName = string.IsNullOrWhiteSpace(media.AuthorName) ? presentation.Gallery?.DefaultSenderName ?? media.ProviderName : media.AuthorName!;
        var audio = presentation.Gallery is not null
            ? media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Audio)
            : null;
        var galleryTask = preparedGallery ?? PrepareGalleryAsync(media, presentation.Gallery, cancellationToken);
        var musicTask = preparedMusic ?? (audio is not null
            ? DownloadGalleryMusicAsync(media, cancellationToken)
            : Task.FromResult<string?>(null));
        var items = await galleryTask.ConfigureAwait(false);
        var musicPath = items.Any(item => item.VideoPath is not null) ? await musicTask.ConfigureAwait(false) : null;
        var musicMerged = false;
        var hasStaticImages = false;
        var hasUnmergedVideo = false;

        for (var index = 0; index < items.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[index];
            if (item.VideoPath is not null)
            {
                var videoPath = item.VideoPath;
                var merged = false;
                try
                {
                    videoPath = await delivery.HostServices.BuildLivePhotoVideoAsync(delivery.Config,
                        new ProviderLivePhotoVideoRequest(videoPath, item.ImagePath, musicPath, item.LoopCount), cancellationToken).ConfigureAwait(false);
                    merged = musicPath is not null;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    BotLog.Warning($"MyParser Live Photo 循环或配乐处理失败，保留原始动态视频: media_id={media.MediaId}, index={index}, error={ex.Message}");
                }

                var thumbUri = item.ImagePath is not null ? new Uri(item.ImagePath).AbsoluteUri : item.ImageUri;
                var segment = await delivery.HostServices.BuildLocalVideoSegmentAsync(delivery.Config,
                    new ProviderLocalVideoSegmentRequest($"{media.ProviderName}图文视频", $"{media.MediaId}_{index + 1:D2}",
                        videoPath, new Uri(videoPath).AbsoluteUri, thumbUri, "live_photo_id"), cancellationToken).ConfigureAwait(false);
                galleryMessages.Add(new OutgoingForwardedMessage(senderId, senderName, [segment.Segment]));
                musicMerged |= merged;
                hasUnmergedVideo |= !merged;
            }
            else if (!string.IsNullOrWhiteSpace(item.ImageUri))
            {
                galleryMessages.Add(new OutgoingForwardedMessage(senderId, senderName, [new ImageSegment(item.ImageUri)]));
                hasStaticImages = true;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (galleryMessages.Count == 0 && images.Length > 0)
            throw MediaDeliveryFailure.Image("没有可发送的图集媒体。");

        var gallerySendTimer = Stopwatch.StartNew();
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 图文媒体发送开始: media_id={media.MediaId}, count={galleryMessages.Count}");
        if (galleryMessages.Count == 1)
        {
            var sent = await delivery.HostServices.SendSegmentsAsync(message, galleryMessages[0].Segments).ConfigureAwait(false);
            if (hasStaticImages)
                MediaDeliveryFailure.EnsureImageSent(sent);
            else if (!sent.IsSuccess || string.IsNullOrWhiteSpace(sent.MessageId))
                throw new MediaDeliveryFailure(MediaDeliveryStage.Send, new IOException(sent.ErrorMessage));
        }
        else if (galleryMessages.Count > 1)
        {
            var title = string.IsNullOrWhiteSpace(media.Title) ? media.ProviderName : TextPreviewFormatter.TrimLine(media.Title, 48);
            var preview = images.Take(4).Select((_, index) => $"图片 {index + 1}").ToArray();
            var level = await ForwardSender.SendAsync(message, new ForwardPackage(galleryMessages, title)
            {
                Preview = preview,
                Summary = images.Length > MediaDeliveryLimits.MaxForwardNodes
                    ? $"共 {images.Length} 张 · 展示前 {MediaDeliveryLimits.MaxForwardNodes} 张"
                    : $"共 {galleryMessages.Count} 张",
                Prompt = media.ProviderName,
                ProviderId = media.ProviderId, MediaId = media.MediaId,
                Platform = presentation.Gallery?.Platform,
            }, cancellationToken).ConfigureAwait(false);
            if (level == ForwardDeliveryLevel.Nothing)
            {
                if (hasStaticImages) throw MediaDeliveryFailure.Image();
                throw new MediaDeliveryFailure(MediaDeliveryStage.Send, new IOException("图文视频发送失败。"));
            }
        }

        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 图文媒体发送完成: media_id={media.MediaId}, elapsed_ms={gallerySendTimer.ElapsedMilliseconds}");
        if (audio is not null && (!musicMerged || hasStaticImages || hasUnmergedVideo))
            await audioDelivery.SendTrackAsync(message, media, audioReply: null, cancellationToken, await musicTask.ConfigureAwait(false),
                preparedRecords: preparedRecords).ConfigureAwait(false);
    }
}
