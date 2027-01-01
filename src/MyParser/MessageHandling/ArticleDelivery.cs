using System.Globalization;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using static Shirobot.Plugin.MyParser.MessageHandling.MediaRequests;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class ArticleDelivery(IProviderArticleCardRenderer? renderer, MediaDeliveryContext delivery, VideoDelivery videoDelivery)
{
    public async Task SendAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken,
        bool preferCard = false, bool previewOnly = false)
    {
        var content = media.Content.Where(block => block.Attributes.GetValueOrDefault("category")
            is not ("comment" or "comment_overflow")).ToArray();
        if (content.Length == 0 && !string.IsNullOrWhiteSpace(media.Description))
            content = [new MediaContentBlock { Kind = MediaContentKind.Text, Text = media.Description }];
        media = media with { Content = content };

        var title = string.IsNullOrWhiteSpace(media.Title) ? $"{media.ProviderName}文章" : media.Title;
        var header = BuildHeader(media);
        var imageNumbers = ArticleContent.NumberImages(content);
        var imageIndices = imageNumbers.ToDictionary(pair => pair.Value, pair => pair.Key);
        var sender = delivery.ForwardSender;
        if (!preferCard && !previewOnly && content.Length > 0 && sender.CanForwardArticle(message))
        {
            var forwardHeader = imageIndices.Count == 0 ? header : string.Join("\n",
                new[] { header, ArticleContent.ImageReplyHint }.Where(line => line.Length > 0));
            if (FitsForward(content, title, forwardHeader, imageNumbers))
            {
                try
                {
                    if (await TryForwardAsync(message, media, title, forwardHeader, imageNumbers, cancellationToken).ConfigureAwait(false) is { } id)
                    {
                        RegisterImageReply(id);
                        return;
                    }
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)
                    and not MediaDeliveryFailure { IsUnconfirmed: true })
                {
                    ParseTaskLog.Warning($"文章原文转发失败，改发卡片: provider={media.ProviderId}, media_id={media.MediaId}, {FailureLogDetails.Describe(ex)}");
                }
            }
        }

        var pages = await RenderAsync(media, title, header, MediaDeliveryLimits.MaxArticleCardPages, cancellationToken)
            .ConfigureAwait(false);
        if (await sender.SendArticleImagesAsync(message, pages, title, media.MediaId, cancellationToken,
                !previewOnly && imageIndices.Count > 0 ? RegisterImageReply : null)
                .ConfigureAwait(false) is null)
            throw MediaDeliveryFailure.Image();

        Task SendOriginalAsync(MessageEvent reply)
        {
            var token = ParseResponseTracker.GetCancellationToken(reply);
            return SendOriginalImageAsync(reply, media, imageIndices,
                token.CanBeCanceled ? token : MyParserRuntime.BackgroundCancellationToken);
        }

        void RegisterImageReply(string cardId, string? page = null)
        {
            if (imageIndices.Count == 0) return;
            delivery.RegisterContentReply(message, cardId, SendOriginalAsync,
                text => ReplyDownloadSubscriptions.ParseImageNumbers(text) is [_]);
            if (page is not null && delivery.HostServices is ProviderHostServices host)
                host.ArticleImageReplies.Register(message, page, SendOriginalAsync);
        }
    }

    private async Task SendOriginalImageAsync(MessageEvent reply, ParsedMedia media, IReadOnlyDictionary<int, int> imageIndices,
        CancellationToken cancellationToken)
    {
        if (ReplyDownloadSubscriptions.ParseImageNumbers(reply.GetPlainText()) is not [var number]) return;
        if (!imageIndices.TryGetValue(number, out var index))
        {
            await delivery.ReplyNoticeAsync(reply, "图片编号无效", $"当前图文共 {imageIndices.Count} 张图。",
                $"请回复 #1 至 #{imageIndices.Count} 中的一个编号。").ConfigureAwait(false);
            return;
        }

        try
        {
            var image = await delivery.HostServices.BuildProviderImageAsync(
                CreateArticleImageRequest(media, media.Content[index].Url, index, persist: false), cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(image.Uri)) throw MediaDeliveryFailure.Image("未能下载编号对应的原图。");
            cancellationToken.ThrowIfCancellationRequested();
            var sent = await delivery.HostServices.SendImageAsync(reply, new ImageSegment(image.Uri) { Summary = $"#{number}" })
                .ConfigureAwait(false);
            MediaDeliveryFailure.EnsureImageSent(sent);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            await delivery.ReportFailureAsync(reply, ProviderFailureKind.MediaDelivery,
                ex as MediaDeliveryFailure ?? new MediaDeliveryFailure(MediaDeliveryStage.ImageDelivery, ex),
                $"media_id={media.MediaId}, image_number={number}").ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<string>> RenderAsync(ParsedMedia media, string title, string header,
        int? maxPages, CancellationToken cancellationToken)
    {
        if (renderer is not null)
        {
            try
            {
                var pages = await renderer.RenderArticleAsync(media, maxPages, cancellationToken).ConfigureAwait(false);
                if (pages.Count > 0 && (maxPages is null || pages.Count <= maxPages))
                    return pages;
                ParseTaskLog.Warning($"文章卡片返回无效页数: provider={media.ProviderId}, media_id={media.MediaId}, pages={pages.Count}");
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                ParseTaskLog.Warning($"文章专属卡片渲染失败: provider={media.ProviderId}, media_id={media.MediaId}, {FailureLogDetails.Describe(ex)}");
            }
        }
        return await new GenericArticleCardRenderer(delivery.HostServices).RenderAsync(media, title, header, maxPages, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool FitsForward(IReadOnlyList<MediaContentBlock> content, string title, string header,
        IReadOnlyDictionary<int, int> imageNumbers) =>
        content.Count < MediaDeliveryLimits.MaxArticleForwardNodes
        && content.Count(block => block.Kind is MediaContentKind.Image or MediaContentKind.Video)
            <= MediaDeliveryLimits.MaxArticleForwardMedia
        && title.Length + (long)header.Length + (header.Length > 0 ? 1 : 0) + content.Sum(block =>
            (long)(block.Kind == MediaContentKind.Image && !string.IsNullOrWhiteSpace(block.Url)
                ? 0 : ArticleContent.DisplayText(block).Length) + block.Caption.Length)
            + imageNumbers.Values.Sum(number => $"#{number}".Length)
            <= MediaDeliveryLimits.MaxArticleForwardTextLength;

    private async Task<string?> TryForwardAsync(MessageEvent message, ParsedMedia media, string title, string header,
        IReadOnlyDictionary<int, int> imageNumbers, CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(4);
        var author = string.IsNullOrWhiteSpace(media.AuthorName) ? media.ProviderName : media.AuthorName;
        var body = await Task.WhenAll(media.Content.Select(async (block, index) =>
        {
            var segments = new List<MessageSegment>();
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (imageNumbers.TryGetValue(index, out var number))
                {
                    var image = await delivery.HostServices.BuildProviderImageAsync(CreateArticleImageRequest(media, block.Url, index, persist: false), cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(image.Uri)) throw new IOException("文章原图未下载成功。");
                    var label = $"#{number}";
                    segments.Add(new TextSegment(label));
                    segments.Add(new ImageSegment(image.Uri) { Summary = label });
                }
                else if (block.Kind == MediaContentKind.Video && !string.IsNullOrWhiteSpace(block.Url)
                    && delivery.Config.IsVideoDeliveryEnabled()
                    && media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Video && asset.Url == block.Url) is { } video)
                {
                    var (fileUri, path) = await videoDelivery.DownloadVideoAsync(
                        media with { Kind = ParsedMediaKind.Video, Assets = [video] }, cancellationToken).ConfigureAwait(false);
                    var local = await delivery.HostServices.BuildLocalVideoSegmentAsync(delivery.Config,
                        new ProviderLocalVideoSegmentRequest(media.ProviderName, $"{media.MediaId}_{index}", path, fileUri, media.CoverUrl),
                        cancellationToken).ConfigureAwait(false);
                    segments.Add(local.Segment);
                }
                else if (ArticleContent.DisplayText(block) is { Length: > 0 } text)
                {
                    segments.Add(new TextSegment(text));
                }
                if (!string.IsNullOrWhiteSpace(block.Caption)) segments.Add(new TextSegment(block.Caption));
                return new OutgoingForwardedMessage(message.SelfId!, author, segments);
            }
            finally { slots.Release(); }
        })).ConfigureAwait(false);

        var heading = string.IsNullOrWhiteSpace(header) ? title : $"{title}\n{header}";
        OutgoingForwardedMessage[] nodes =
        [
            new(message.SelfId!, author, [new TextSegment(heading)]),
            .. body.Where(node => node.Segments.Count > 0),
        ];
        cancellationToken.ThrowIfCancellationRequested();
        return await delivery.ForwardSender.TrySendForwardAsync(message,
            new ForwardPackage(nodes, TextPreviewFormatter.TrimLine(title, 48))
            {
                Prompt = $"{media.ProviderName}文章",
                ProviderId = media.ProviderId,
                MediaId = media.MediaId,
            }).ConfigureAwait(false);
    }

    private static string BuildHeader(ParsedMedia media)
    {
        var published = media.PublishedAt?.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);
        var tags = string.Join(" ", media.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)));
        return string.Join("\n", new[]
        {
            string.IsNullOrWhiteSpace(media.AuthorName) ? null : $"作者：{media.AuthorName}",
            string.IsNullOrWhiteSpace(published) ? null : $"发布时间：{published}",
            tags.Length == 0 ? null : $"话题：{tags}",
            media.SourceUrl,
        }.Where(line => !string.IsNullOrWhiteSpace(line)));
    }
}
