using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Shirobot.Plugin.MyParser.CardRendering;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using static Shirobot.Plugin.MyParser.MessageHandling.MediaRequests;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class CommentDelivery(ProviderMessageHandlerContext context, MediaDeliveryContext delivery,
    ReplyDownloadSubscriptions contentReplies)
{
    public async Task PresentOnlyAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken)
    {
        var commentMedia = media;
        // 解析时没带评论（例如评论抓取关闭）时，支持翻页接口的平台直接拉第一页。
        if (!HasComments(commentMedia) && context.PrimaryProvider is IProviderCommentPaginator paginator)
        {
            try
            {
                var pageSize = GetPageSize(paginator);
                var page = await paginator.FetchCommentsPageAsync(media, string.Empty, pageSize, cancellationToken).ConfigureAwait(false);
                if (page is { Comments.Count: > 0 })
                {
                    commentMedia = media with
                    {
                        Content = media.Content.Concat(page.Comments).ToArray(),
                        Attributes = new Dictionary<string, string>(media.Attributes, StringComparer.Ordinal)
                        {
                            ["comment_cursor"] = page.NextCursor ?? string.Empty,
                            ["comment_has_more"] = page.HasMore.ToString(),
                        },
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ParseTaskLog.Warning($"评论获取失败: provider={media.ProviderId}, media_id={media.MediaId}, stage=comments, {FailureLogDetails.Describe(ex)}");
                await delivery.RemoveReactionAsync(message, "351").ConfigureAwait(false);
                await delivery.ReplyNoticeAsync(message, "评论获取失败", "评论接口请求失败，请稍后重试。",
                    "如持续失败，请联系管理员查看日志。").ConfigureAwait(false);
                return;
            }
        }

        ParseTaskLog.Info($"评论解析: provider={media.ProviderId}, media_id={media.MediaId}, comments={commentMedia.Content.Count(IsCommentBlock)}");
        if (!HasComments(commentMedia))
        {
            await delivery.RemoveReactionAsync(message, "351").ConfigureAwait(false);
            await delivery.ReplyNoticeAsync(message, "未获取到评论", "作品暂无可展示的评论，或评论区暂不可访问。",
                "请确认原作品的评论区是否可访问。").ConfigureAwait(false);
            return;
        }

        var card = await PrepareCardAsync(commentMedia, cancellationToken).ConfigureAwait(false);
        await SendPreparedAsync(message, commentMedia, card, cancellationToken).ConfigureAwait(false);
        await delivery.ReactAsync(message, "426").ConfigureAwait(false);
    }

    public static bool HasComments(ParsedMedia media) => media.Content.Any(IsCommentBlock);

    private static bool IsCommentBlock(MediaContentBlock block) => block.Attributes.GetValueOrDefault("category") == "comment";

    public async Task SendPreparedAsync(MessageEvent message, ParsedMedia media, string? card, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(card))
        {
            await SendFallbackAsync(message, media, cancellationToken).ConfigureAwait(false);
            return;
        }

        var sent = await delivery.HostServices.SendImageAsync(message, new ImageSegment(card)).ConfigureAwait(false);
        var messageId = MediaDeliveryFailure.EnsureImageSent(sent);
        ParseTaskLog.Success($"评论卡片已发送: provider={media.ProviderId}, media_id={media.MediaId}, stage=send");
        RegisterCommentCardInteractions(message, messageId, media);
    }

    public void RegisterCommentCardInteractions(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (delivery.Config.DevelopmentMode) return;
        RegisterCommentFloorReply(message, cardMessageId, media);
        RegisterCommentImagesReply(message, cardMessageId, media);
        RegisterCommentGifReply(message, cardMessageId, media);
        RegisterCommentPaginationReply(message, cardMessageId, media);
    }

    private void RegisterCommentFloorReply(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (context.BotContext?.Message is null) return;
        var allComments = media.Content
            .Where(block => block.Attributes.GetValueOrDefault("category") == "comment")
            .Take(30)
            .ToArray();
        // 与评论卡片使用同一套编号：卡片上每张图左上角的 #N。
        var slots = CommentImageNumbering.Number(allComments);
        if (slots.Count == 0) return;

        contentReplies.Register(context.BotContext.Message, message, cardMessageId, ReplyDownloadSubscriptions.Lifetime, async reply =>
        {
            var numbers = ParseRequestedImageNumbers(reply.GetPlainText());
            BotLog.Info($"MyParser 开始处理评论图片编号取图请求: media_id={media.MediaId}, numbers={string.Join(',', numbers)}, total={slots.Count}, target={cardMessageId}");
            var selected = numbers.Where(n => n >= 1 && n <= slots.Count).Select(n => slots[n - 1]).ToArray();
            if (selected.Length == 0)
            {
                await delivery.ReplyNoticeAsync(reply, "图片编号无效", $"当前页共 {slots.Count} 张评论图片。",
                    $"请回复 1~{slots.Count} 的图片编号。").ConfigureAwait(false);
                return;
            }

            // 同一条评论的多张图合并成一组发送，保持请求顺序并去重。
            var urlsByComment = new Dictionary<MediaContentBlock, List<string>>();
            var order = new List<MediaContentBlock>();
            foreach (var slot in selected)
            {
                var block = allComments[slot.CommentIndex];
                IEnumerable<string> urls = slot.ReplyIndex is { } replyIndex
                    ? CommentReplies.Decode(block).ElementAtOrDefault(replyIndex)?.ImageUrl is { Length: > 0 } replyUrl ? [replyUrl] : []
                    : SelectOwnCommentImageUrls(block);
                if (!urlsByComment.TryGetValue(block, out var list))
                {
                    list = [];
                    urlsByComment[block] = list;
                    order.Add(block);
                }
                foreach (var url in urls)
                    if (!list.Contains(url)) list.Add(url);
            }

            var mediaComments = order.Where(block => urlsByComment[block].Count > 0).ToArray();
            await SendCommentMediaDirectlyAsync(reply, media, mediaComments, block => urlsByComment[block],
                "comment_floor", includeText: false, emptyMessage: "该编号没有可发送的图片或 GIF。", MyParserRuntime.BackgroundCancellationToken).ConfigureAwait(false);
        }, IsImageNumberReplyKeyword);
    }

    private void RegisterCommentImagesReply(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (context.BotContext?.Message is null) return;
        var comments = media.Content.Where(block => block.Attributes.GetValueOrDefault("category") == "comment"
            && SelectCommentImageUrls(block).Count > 0).Take(30).ToArray();
        if (comments.Length == 0) return;
        contentReplies.Register(context.BotContext.Message, message, cardMessageId, ReplyDownloadSubscriptions.Lifetime, async reply =>
        {
            BotLog.Info($"MyParser 开始处理评论原图请求: media_id={media.MediaId}, count={comments.Length}, target={cardMessageId}");
            await SendCommentMediaDirectlyAsync(reply, media, comments, SelectCommentImageUrls,
                "comment_original", includeText: true, emptyMessage: "当前页评论区没有图片。", MyParserRuntime.BackgroundCancellationToken).ConfigureAwait(false);
        }, text => text.Trim() == ForwardFallbackSender.ReplyKeyword);
    }

    private void RegisterCommentGifReply(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (context.BotContext?.Message is null) return;
        var imageComments = media.Content
            .Where(block => block.Attributes.GetValueOrDefault("category") == "comment"
                && SelectCommentImageUrls(block).Count > 0)
            .Take(30)
            .ToArray();
        contentReplies.Register(context.BotContext.Message, message, cardMessageId, ReplyDownloadSubscriptions.Lifetime, async reply =>
        {
            BotLog.Info($"MyParser 开始处理评论 GIF 请求: media_id={media.MediaId}, candidates={imageComments.Length}, target={cardMessageId}");
            await SendCommentMediaDirectlyAsync(reply, media, imageComments, SelectCommentImageUrls,
                "comment_gif", includeText: false, emptyMessage: "当前页评论区没有 GIF 动图。", MyParserRuntime.BackgroundCancellationToken, onlyAnimated: true).ConfigureAwait(false);
        }, IsGifReplyKeyword);
    }

    private void RegisterCommentPaginationReply(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (context.BotContext?.Message is null || context.PrimaryProvider is not IProviderCommentPaginator paginator) return;
        contentReplies.Register(context.BotContext.Message, message, cardMessageId, ReplyDownloadSubscriptions.Lifetime, async reply =>
        {
            var cancellationToken = MyParserRuntime.BackgroundCancellationToken;
            try
            {
                var nextMedia = await TryLoadNextCommentPageAsync(paginator, media, GetPageSize(paginator), cancellationToken).ConfigureAwait(false);
                if (nextMedia is null)
                {
                    await delivery.ReplyNoticeAsync(reply, "评论已到底", "没有更多评论了。").ConfigureAwait(false);
                    return;
                }

                var nextCard = await PrepareCardAsync(nextMedia, cancellationToken).ConfigureAwait(false);
                await SendPreparedAsync(reply, nextMedia, nextCard, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ParseTaskLog.Warning($"评论翻页失败: media_id={media.MediaId}, stage=comments, {FailureLogDetails.Describe(ex)}");
                await delivery.ReplyNoticeAsync(reply, "评论翻页失败", "未能获取下一页评论。", "请稍后再试。").ConfigureAwait(false);
            }
        }, IsNextPageKeyword);
    }

    private static async Task<ParsedMedia?> TryLoadNextCommentPageAsync(
        IProviderCommentPaginator paginator,
        ParsedMedia media,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var overflow = media.Content
            .Where(block => block.Attributes.GetValueOrDefault("category") == "comment_overflow")
            .ToArray();
        var hasApiMore = string.Equals(media.Attributes.GetValueOrDefault("comment_has_more"), bool.TrueString, StringComparison.OrdinalIgnoreCase);
        var cursor = media.Attributes.GetValueOrDefault("comment_cursor");
        var nextPage = (int.TryParse(media.Attributes.GetValueOrDefault("comment_page"), out var currentPage) && currentPage > 0 ? currentPage : 1) + 1;

        if (overflow.Length > 0)
        {
            var promoted = overflow.Take(pageSize).Select(PromoteOverflowBlock).ToArray();
            var remaining = overflow.Skip(pageSize).ToArray();
            var updatedAttributes = new Dictionary<string, string>(media.Attributes, StringComparer.Ordinal)
            {
                ["comment_has_more"] = (remaining.Length > 0 || (hasApiMore && !string.IsNullOrWhiteSpace(cursor))).ToString(),
                ["comment_page"] = nextPage.ToString(CultureInfo.InvariantCulture),
            };
            return media with
            {
                Content = promoted.Concat(remaining).ToArray(),
                Attributes = updatedAttributes,
            };
        }

        if (!hasApiMore || string.IsNullOrWhiteSpace(cursor)) return null;
        var page = await paginator.FetchCommentsPageAsync(media, cursor, pageSize, cancellationToken).ConfigureAwait(false);
        if (page is null || page.Comments.Count == 0) return null;

        var nextAttributes = new Dictionary<string, string>(media.Attributes, StringComparer.Ordinal)
        {
            ["comment_cursor"] = page.NextCursor ?? string.Empty,
            ["comment_has_more"] = page.HasMore.ToString(),
            ["comment_page"] = nextPage.ToString(CultureInfo.InvariantCulture),
        };
        return media with
        {
            Content = page.Comments.ToArray(),
            Attributes = nextAttributes,
        };
    }

    private int GetPageSize(IProviderCommentPaginator paginator) =>
        Math.Clamp(paginator.GetCommentPageSize(delivery.Config), 1, 30);

    private static MediaContentBlock PromoteOverflowBlock(MediaContentBlock block)
    {
        var attributes = new Dictionary<string, string>(block.Attributes, StringComparer.Ordinal)
        {
            ["category"] = "comment",
        };
        return block with { Attributes = attributes };
    }

    private async Task SendCommentMediaDirectlyAsync(
        MessageEvent reply,
        ParsedMedia media,
        IReadOnlyList<MediaContentBlock> comments,
        Func<MediaContentBlock, IReadOnlyList<string>> selectUrls,
        string filePrefix,
        bool includeText,
        string emptyMessage,
        CancellationToken cancellationToken,
        bool onlyAnimated = false)
    {
        var candidates = comments.SelectMany((block, commentIndex) =>
        {
            var name = string.IsNullOrWhiteSpace(block.Caption) ? media.ProviderName : block.Caption;
            var text = block.Text?.Trim();
            var caption = includeText && !string.IsNullOrWhiteSpace(text) && text is not ("[图片]" or "[表情]")
                ? $"{name}：{text}"
                : null;
            return selectUrls(block).Select((url, imageIndex) =>
                (Url: url, Caption: imageIndex == 0 ? caption : null, CommentIndex: commentIndex, ImageIndex: imageIndex));
        }).Take(MediaDeliveryLimits.MaxForwardNodes);
        var headers = GetImageHeaders(media);
        var items = await MessageFetchConcurrency.SelectParallelOrderedAsync(candidates, MessageFetchConcurrency.DefaultImageConcurrency, async item =>
        {
            try
            {
                var image = await delivery.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                    media.ProviderName, item.Url, media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_{filePrefix}_{item.CommentIndex:D2}_{item.ImageIndex:D2}",
                    request => ApplyHeaders(request, headers), PersistLocalFile: onlyAnimated), cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(image.Uri) || onlyAnimated && !MediaBitmapDecoder.IsAnimatedImage(image.LocalPath, image.Uri))
                    return null;
                var segment = new ImageSegment(image.Uri);
                return new OutgoingForwardedMessage(reply.Sender.Id, media.ProviderName,
                    item.Caption is { } caption ? [new TextSegment(caption), segment] : [segment]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BotLog.Warning($"MyParser 评论媒体下载失败: media_id={media.MediaId}, error={ex.Message}");
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);

        var nodes = items.OfType<OutgoingForwardedMessage>().ToArray();
        if (nodes.Length == 0)
        {
            await delivery.ReplyNoticeAsync(reply, "未获取到评论媒体", emptyMessage).ConfigureAwait(false);
            return;
        }

        try
        {
            var level = await delivery.ForwardSender.SendOriginalsAsync(reply, new ForwardPackage(nodes, "评论原图")
            {
                ProviderId = media.ProviderId,
                MediaId = media.MediaId,
            }, cancellationToken).ConfigureAwait(false);
            if (level == ForwardDeliveryLevel.Nothing)
                await delivery.ReplyNoticeAsync(reply, "无法发送评论媒体", "当前会话无法一次发送这些原图。").ConfigureAwait(false);
        }
        catch (MediaDeliveryFailure ex)
        {
            await delivery.ReportFailureAsync(reply, ProviderFailureKind.MediaDelivery, ex, $"media_id={media.MediaId}").ConfigureAwait(false);
        }
    }

    /// <summary>评论本身的图片（不含楼中楼回复）。</summary>
    private static IReadOnlyList<string> SelectOwnCommentImageUrls(MediaContentBlock block)
    {
        var list = DecodeUrlListAttribute(block.Attributes.GetValueOrDefault("image_urls"));
        if (list.Count > 0) return list;
        var single = block.Attributes.GetValueOrDefault("image_url");
        return string.IsNullOrWhiteSpace(single) ? [] : [single];
    }

    private static IReadOnlyList<string> SelectCommentImageUrls(MediaContentBlock block)
    {
        var urls = new List<string>(SelectOwnCommentImageUrls(block));

        foreach (var reply in CommentReplies.Decode(block))
        {
            if (!string.IsNullOrWhiteSpace(reply.ImageUrl)) urls.Add(reply.ImageUrl);
        }

        return urls.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<string> DecodeUrlListAttribute(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? [])
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool IsGifReplyKeyword(string text)
    {
        var value = text.Trim();
        return value.Equals("gif", StringComparison.OrdinalIgnoreCase)
            || value.Equals("动图", StringComparison.OrdinalIgnoreCase)
            || value.Equals("表情", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNextPageKeyword(string text)
    {
        var value = text.Trim();
        return value.Equals("下一页", StringComparison.OrdinalIgnoreCase)
            || value.Equals("下页", StringComparison.OrdinalIgnoreCase)
            || value.Equals("更多", StringComparison.OrdinalIgnoreCase)
            || value.Equals("next", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsImageNumberReplyKeyword(string text) => ParseRequestedImageNumbers(text).Count > 0;

    /// <summary>解析 "3"、"#3" 或多个编号 "1 3、5"。</summary>
    private static IReadOnlyList<int> ParseRequestedImageNumbers(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var tokens = text.Trim().Split([' ', '\t', ',', '，', '、', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0 || tokens.Length > 10) return [];
        var numbers = new List<int>(tokens.Length);
        foreach (var raw in tokens)
        {
            if (!int.TryParse(raw.TrimStart('#', '＃'), out var number) || number <= 0) return [];
            if (!numbers.Contains(number)) numbers.Add(number);
        }
        return numbers;
    }

    public async Task<string?> PrepareCardAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        if (context.CardRenderer is null) return null;
        var timer = Stopwatch.StartNew();
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 评论卡片准备开始: provider={media.ProviderId}, media_id={media.MediaId}");
        try
        {
            return await context.CardRenderer.RenderAsync(media, ProviderCardPurpose.Comments, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            ParseTaskLog.Warning($"评论卡片准备失败，改发文字: media_id={media.MediaId}, stage=render_comments, {FailureLogDetails.Describe(ex)}");
            return null;
        }
        finally
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 评论卡片准备结束: media_id={media.MediaId}, elapsed_ms={timer.ElapsedMilliseconds}");
        }
    }

    private async Task SendFallbackAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = ForwardFallbackSender.BuildText(media.Content.Where(IsCommentBlock)
            .Select(block => $"{block.Caption}: {block.Text ?? (block.Kind == MediaContentKind.Image ? "[图片]" : "")}"));
        if (text.Length > 0) await delivery.ReplyAsync(message, text).ConfigureAwait(false);
    }
}
