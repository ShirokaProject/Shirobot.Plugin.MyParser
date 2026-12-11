using System.Globalization;
using System.Net;
using System.Diagnostics;
using System.Text.Json;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Services;
using MyParser.Provider.BiliBili.Parsing;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class UnifiedMediaMessageHandler(ProviderMessageHandlerContext context) : ProviderMessageHandlerBase(context)
{
    private readonly ProviderMediaCardRenderer _cardRenderer = new(context.BotContext, context.HostServices);
    private readonly Func<MessageEvent, string, Task>? _replyPreviewHandler = context.ReplyPreviewHandler;
    private readonly ReplyDownloadSubscriptions _audioDownloads = new();
    private readonly ReplyDownloadSubscriptions _contentReplies = new();
    private static readonly SemaphoreSlim DouyinMusicVideoGate = new(1);
    private ForwardFallbackSender? _forwardSender;
    /// <summary>聊天记录的多平台兜底发送：合并转发 → 单条多媒体 → 长图 → 回复「原图」才发。</summary>
    private ForwardFallbackSender ForwardSender => _forwardSender ??= new ForwardFallbackSender(BotContext?.Message, HostServices, _contentReplies);
    private VoiceFallbackSender? _voiceSender;
    /// <summary>语音的多平台兜底发送：原音频语音 → Silk 语音 → 上传 MP3 文件。</summary>
    private VoiceFallbackSender VoiceSender => _voiceSender ??= new VoiceFallbackSender(BotContext?.Message, HostServices, Config);
    public override string ProviderId => PrimaryProvider.Id;

    protected override async Task PresentAsync(
        MessageEvent message,
        ParsedMedia media,
        bool silentProviderMismatch,
        CancellationToken cancellationToken)
    {
        using var preparationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var videoDownload = media.Kind == ParsedMediaKind.Video && Config.IsVideoDeliveryEnabled()
                            && media.Attributes.GetValueOrDefault("preview_only") != "true"
            ? DownloadVideoAsync(media, preparationCts.Token)
            : null;
        var audioDownload = media.Kind == ParsedMediaKind.Track
            ? DownloadTrackAsync(media, preparationCts.Token)
            : media.Kind == ParsedMediaKind.Gallery && media.ProviderId == "douyin"
                ? DownloadGalleryMusicAsync(media, preparationCts.Token)
                : null;
        var galleryDownload = media.Kind == ParsedMediaKind.Gallery
            ? PrepareGalleryAsync(media, preparationCts.Token)
            : null;
        var prepareVoice = media.Kind == ParsedMediaKind.Track
            || media.ProviderId == "douyin" && media.Kind == ParsedMediaKind.Gallery
                && media.Assets.Where(asset => asset.Kind == MediaAssetKind.Image).Select((_, index) => index)
                    .Any(index => !Config.IsVideoDeliveryEnabled()
                        || string.IsNullOrWhiteSpace(media.Attributes.GetValueOrDefault($"gallery_live_photo_{index}")));
        // 按目标会话的语音策略提前编码；其他会话直接发送原音频。
        var recordPreparation = prepareVoice && audioDownload is not null && VoiceSender.NeedsSilk(message)
            ? Task.Run(async () => await PrepareTrackSegmentsAsync(message, media,
                await audioDownload.ConfigureAwait(false), preparationCts.Token).ConfigureAwait(false), preparationCts.Token)
            : null;
        try
        {
            await PresentPreparedAsync(message, media, videoDownload, audioDownload, galleryDownload, recordPreparation, preparationCts.Token).ConfigureAwait(false);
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
        Task<(string FileUri, string LocalPath)>? videoDownload,
        Task<string?>? audioDownload,
        Task<PreparedGalleryItem[]>? galleryDownload,
        Task<IReadOnlyList<RecordOutgoingSegment>>? recordPreparation,
        CancellationToken cancellationToken)
    {
        if (media.Kind == ParsedMediaKind.Video)
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 视频投递计划: provider={media.ProviderId}, media_id={media.MediaId}, preview_only={media.Attributes.GetValueOrDefault("preview_only", "false")}, video_streams={media.Assets.Count(asset => asset.Kind == MediaAssetKind.Video)}, audio_streams={media.Assets.Count(asset => asset.Kind == MediaAssetKind.Audio)}, development_mode={Config.DevelopmentMode}, send_video_segment={Config.SendVideoSegment}");
        var singlePictureGallery = media.ProviderId == "douyin" && media.Kind == ParsedMediaKind.Gallery
            && media.Assets.Count(asset => asset.Kind == MediaAssetKind.Image) == 1
            && (!Config.IsVideoDeliveryEnabled()
                || string.IsNullOrWhiteSpace(media.Attributes.GetValueOrDefault("gallery_live_photo_0")));
        var coverEnabled = Config.IsCoverEnabled(media.ProviderId) && !singlePictureGallery;
        string? coverMessageId = null;
        // 长文章在只能走长图的平台上，长图本身就是完整文章，不再额外发封面卡片。
        if (coverEnabled && !(media.ProviderId is ("heybox" or "douyin") && media.Kind == ParsedMediaKind.Article
                              && ForwardSender.PredictLevel(message) >= ForwardDeliveryLevel.LongImage))
        {
            coverMessageId = await SendCoverAsync(message, media, cancellationToken, audioDownload).ConfigureAwait(false);
        }

        var coverSent = coverMessageId is not null;
        using var commentsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hasComments = media.Content.Any(block => block.Attributes.GetValueOrDefault("category") == "comment");
        var commentsTask = hasComments ? PrepareCommentsCardAsync(media, commentsCts.Token) : null;
        try
        {
            var pageCount = int.TryParse(media.Attributes.GetValueOrDefault("pages"), out var pages)
                ? Math.Max(1, pages) : Math.Max(1, media.Kind == ParsedMediaKind.Collection ? media.Assets.Count : 1);
            if (!coverSent && media.ProviderId is ("bilibili" or "bilibili-bangumi")
                && media.Kind is ParsedMediaKind.Video or ParsedMediaKind.Collection
                && (coverEnabled || pageCount > 1))
            {
                var currentPage = int.TryParse(media.Attributes.GetValueOrDefault("requested_page"), out var page)
                    ? Math.Clamp(page, 1, pageCount) : 1;
                var text = $"{media.Title}\n{media.SourceUrl}";
                if (media.ProviderId == "bilibili-bangumi")
                    text += $"\n当前解析 第{currentPage}/{pageCount}集，10分钟内回复数字解析并发送剧集。";
                else if (pageCount > 1)
                    text += $"\n当前解析 P{currentPage}/{pageCount}，当前多P，用数字或 p 加数字回复本消息解析并发送对应 P。";
                var sent = await ReplyAsync(message, text).ConfigureAwait(false);
                RegisterMediaSelection(message, sent, media, pageCount);
            }

            var succeeded = true;
            switch (media.Kind)
            {
                case ParsedMediaKind.Video:
                    if (Config.IsVideoDeliveryEnabled() && media.Attributes.GetValueOrDefault("preview_only") != "true")
                    {
                        succeeded = await SendVideoAsync(message, media, cancellationToken, videoDownload).ConfigureAwait(false);
                    }
                    else
                    {
                        var reason = media.Attributes.GetValueOrDefault("preview_only") == "true"
                            ? "preview_only" : Config.DevelopmentMode ? "development_mode" : "send_video_segment_disabled";
                        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 跳过视频投递: provider={media.ProviderId}, media_id={media.MediaId}, reason={reason}");
                    }
                    var accompanyingImages = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Image).ToArray();
                    if (accompanyingImages.Length > 0)
                    {
                        await SendGalleryAsync(message, media with
                        {
                            Kind = ParsedMediaKind.Gallery,
                            Assets = accompanyingImages,
                        }, cancellationToken).ConfigureAwait(false);
                    }
                    break;
                case ParsedMediaKind.Track:
                    succeeded = await SendTrackAsync(message, media, cancellationToken, preparedDownload: audioDownload, preparedRecords: recordPreparation).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Article:
                    if (media.ProviderId is "heybox" or "douyin")
                        await SendArticleForwardAsync(message, media, cancellationToken).ConfigureAwait(false);
                    else if (media.ProviderId != "bilibili-article" || !coverSent)
                        await SendContentAsync(message, media, cancellationToken).ConfigureAwait(false);
                    else if (media.Attributes.GetValueOrDefault("is_dynamic") == "true")
                        await SendDynamicImagesAsync(message, media, coverMessageId, cancellationToken).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Gallery:
                    await SendGalleryAsync(message, media, cancellationToken, galleryDownload, audioDownload, recordPreparation).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Collection:
                    if (media.ProviderId is not ("bilibili" or "bilibili-bangumi")) await SendCollectionAsync(message, media).ConfigureAwait(false);
                    break;
                case ParsedMediaKind.Live:
                    succeeded = await SendLiveInfoAsync(message, media, cancellationToken).ConfigureAwait(false);
                    break;
            }

            if (succeeded)
            {
                await ReactAsync(message, "426", ReactionPlatformName).ConfigureAwait(false);
                BotLog.Info($"MyParser {ReactionPlatformName} 媒体发送完成。");
            }
            if (commentsTask is not null)
            {
                var commentsCard = await commentsTask.ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(commentsCard))
                {
                    var sentCard = await SendImageAsync(message, new ImageSegment(commentsCard)).ConfigureAwait(false);
                    BotLog.Info($"MyParser 评论卡片已发送: media_id={media.MediaId}, success={sentCard.IsSuccess}, message_id={sentCard.MessageId ?? "<null>"}");
                    // 评论卡片里的图片是缩略图：支持回复「原图」、回复「gif/动图」、回复「下一页」翻页。
                    if (sentCard.IsSuccess && !string.IsNullOrWhiteSpace(sentCard.MessageId))
                        RegisterCommentCardInteractions(message, sentCard.MessageId, media);
                }
                else
                    await SendContentAsync(message, media with
                    {
                        Content = media.Content.Where(block => block.Attributes.GetValueOrDefault("category") == "comment").ToArray(),
                    }, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await commentsCts.CancelAsync().ConfigureAwait(false);
            if (commentsTask is not null)
                try { await commentsTask.ConfigureAwait(false); } catch (Exception) { }
        }

    }

    protected override async Task PresentCommentsOnlyAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken)
    {
        var commentMedia = media;
        // 解析时没带评论（例如评论抓取关闭）时，支持翻页接口的平台直接拉第一页。
        if (!HasComments(commentMedia) && PrimaryProvider is IProviderCommentPaginator paginator)
        {
            try
            {
                var pageSize = Math.Clamp(media.ProviderId == "bilibili" ? Config.BilibiliCommentCount : Config.DouyinCommentCount, 1, 30);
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
                BotLog.Warning($"MyParser 评论解析拉取评论失败: media_id={media.MediaId}, error={ex.Message}");
                await RemoveReactionAsync(message, "351", ReactionPlatformName).ConfigureAwait(false);
                await ReplyNoticeAsync(message, "评论获取失败", "评论接口请求失败，请稍后重试。",
                    "如持续失败，请联系管理员查看日志。").ConfigureAwait(false);
                return;
            }
        }

        BotLog.Info($"MyParser 评论解析: provider={media.ProviderId}, media_id={media.MediaId}, comments={commentMedia.Content.Count(IsCommentBlock)}");
        if (!HasComments(commentMedia))
        {
            await RemoveReactionAsync(message, "351", ReactionPlatformName).ConfigureAwait(false);
            await ReplyNoticeAsync(message, "未获取到评论", "作品暂无可展示的评论，或评论区暂不可访问。",
                "请确认原作品的评论区是否可访问。").ConfigureAwait(false);
            return;
        }

        var card = await PrepareCommentsCardAsync(commentMedia, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(card))
        {
            await SendContentAsync(message, commentMedia with
            {
                Content = commentMedia.Content.Where(IsCommentBlock).ToArray(),
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var sent = await SendImageAsync(message, new ImageSegment(card)).ConfigureAwait(false);
            BotLog.Info($"MyParser 评论卡片已发送(评论解析): media_id={media.MediaId}, success={sent.IsSuccess}, message_id={sent.MessageId ?? "<null>"}");
            if (sent.IsSuccess && !string.IsNullOrWhiteSpace(sent.MessageId))
                RegisterCommentCardInteractions(message, sent.MessageId, commentMedia);
        }
        await ReactAsync(message, "426", ReactionPlatformName).ConfigureAwait(false);

        static bool HasComments(ParsedMedia candidate) => candidate.Content.Any(IsCommentBlock);
        static bool IsCommentBlock(MediaContentBlock block) => block.Attributes.GetValueOrDefault("category") == "comment";
    }

    private void RegisterCommentCardInteractions(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        RegisterCommentFloorReply(message, cardMessageId, media);
        RegisterCommentImagesReply(message, cardMessageId, media);
        RegisterCommentGifReply(message, cardMessageId, media);
        RegisterCommentPaginationReply(message, cardMessageId, media);
    }

    private void RegisterCommentFloorReply(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (BotContext?.Message is null) return;
        var allComments = media.Content
            .Where(block => block.Attributes.GetValueOrDefault("category") == "comment")
            .Take(30)
            .ToArray();
        // 与评论卡片使用同一套编号：卡片上每张图左上角的 #N。
        var slots = CommentImageNumbering.Number(allComments);
        if (slots.Count == 0) return;

        _contentReplies.Register(BotContext.Message, message, cardMessageId, ReplyDownloadSubscriptions.Lifetime, async reply =>
        {
            var numbers = ParseRequestedImageNumbers(reply.GetPlainText());
            BotLog.Info($"MyParser 开始处理评论图片编号取图请求: media_id={media.MediaId}, numbers={string.Join(',', numbers)}, total={slots.Count}, target={cardMessageId}");
            var selected = numbers.Where(n => n >= 1 && n <= slots.Count).Select(n => slots[n - 1]).ToArray();
            if (selected.Length == 0)
            {
                await ReplyNoticeAsync(reply, "图片编号无效", $"当前页共 {slots.Count} 张评论图片。",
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
                "comment_floor", includeText: false, emptyMessage: "该编号没有可发送的图片或 GIF。", CancellationToken.None).ConfigureAwait(false);
        }, IsImageNumberReplyKeyword);
    }

    private void RegisterCommentImagesReply(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (BotContext?.Message is null) return;
        var comments = media.Content.Where(block => block.Attributes.GetValueOrDefault("category") == "comment"
            && SelectCommentImageUrls(block).Count > 0).Take(30).ToArray();
        if (comments.Length == 0) return;
        _contentReplies.Register(BotContext.Message, message, cardMessageId, ReplyDownloadSubscriptions.Lifetime, async reply =>
        {
            BotLog.Info($"MyParser 开始处理评论原图请求: media_id={media.MediaId}, count={comments.Length}, target={cardMessageId}");
            await SendCommentMediaDirectlyAsync(reply, media, comments, SelectCommentImageUrls,
                "comment_original", includeText: true, emptyMessage: "当前页评论区没有图片。", CancellationToken.None).ConfigureAwait(false);
        }, text => text.Trim() == ForwardFallbackSender.ReplyKeyword);
    }

    private void RegisterCommentGifReply(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (BotContext?.Message is null) return;
        var imageComments = media.Content
            .Where(block => block.Attributes.GetValueOrDefault("category") == "comment"
                && SelectCommentImageUrls(block).Count > 0)
            .Take(30)
            .ToArray();
        _contentReplies.Register(BotContext.Message, message, cardMessageId, ReplyDownloadSubscriptions.Lifetime, async reply =>
        {
            BotLog.Info($"MyParser 开始处理评论 GIF 请求: media_id={media.MediaId}, candidates={imageComments.Length}, target={cardMessageId}");
            await SendCommentMediaDirectlyAsync(reply, media, imageComments, SelectCommentImageUrls,
                "comment_gif", includeText: false, emptyMessage: "当前页评论区没有 GIF 动图。", CancellationToken.None, onlyAnimated: true).ConfigureAwait(false);
        }, IsGifReplyKeyword);
    }

    private void RegisterCommentPaginationReply(MessageEvent message, string cardMessageId, ParsedMedia media)
    {
        if (BotContext?.Message is null || PrimaryProvider is not IProviderCommentPaginator paginator) return;
        _contentReplies.Register(BotContext.Message, message, cardMessageId, ReplyDownloadSubscriptions.Lifetime, async reply =>
        {
            var fetchAll = IsAllCommentsKeyword(reply.GetPlainText());
            BotLog.Info($"MyParser 开始处理评论翻页请求: media_id={media.MediaId}, fetch_all={fetchAll}, target={cardMessageId}");
            var pageSize = Math.Clamp(media.ProviderId == "bilibili" ? Config.BilibiliCommentCount : Config.DouyinCommentCount, 1, 30);
            var currentMedia = media;
            var maxPages = fetchAll ? 10 : 1;
            var sentAny = false;

            try
            {
                for (var pageIndex = 0; pageIndex < maxPages; pageIndex++)
                {
                    var nextMedia = await TryLoadNextCommentPageAsync(paginator, currentMedia, pageSize, CancellationToken.None).ConfigureAwait(false);
                    if (nextMedia is null)
                    {
                        if (!sentAny) await ReplyNoticeAsync(reply, "评论已到底", "没有更多评论了。").ConfigureAwait(false);
                        break;
                    }

                    sentAny = true;
                    currentMedia = nextMedia;
                    var nextCard = await PrepareCommentsCardAsync(nextMedia, CancellationToken.None).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(nextCard))
                    {
                        await SendContentAsync(reply, nextMedia with
                        {
                            Content = nextMedia.Content.Where(block => block.Attributes.GetValueOrDefault("category") == "comment").ToArray(),
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        var sentNext = await SendImageAsync(reply, new ImageSegment(nextCard)).ConfigureAwait(false);
                        if (sentNext.IsSuccess && !string.IsNullOrWhiteSpace(sentNext.MessageId))
                            RegisterCommentCardInteractions(reply, sentNext.MessageId, nextMedia);
                    }

                    if (!fetchAll) break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BotLog.Warning($"MyParser 评论翻页失败: media_id={media.MediaId}, error={ex.Message}");
                await ReplyNoticeAsync(reply, "评论翻页失败", "未能获取下一页评论。", "请稍后再试。").ConfigureAwait(false);
            }
        }, text => IsNextPageKeyword(text) || IsAllCommentsKeyword(text));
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
        if (comments.Count == 0)
        {
            await ReplyNoticeAsync(reply, "未获取到评论媒体", emptyMessage).ConfigureAwait(false);
            return;
        }

        using var gate = new SemaphoreSlim(4);
        var items = await Task.WhenAll(comments.Select(async (block, index) =>
        {
            var urls = selectUrls(block);
            if (urls.Count == 0) return Array.Empty<(string? Caption, string Uri)>();
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var name = string.IsNullOrWhiteSpace(block.Caption) ? media.ProviderName : block.Caption!;
                var text = block.Text?.Trim();
                var caption = includeText && !string.IsNullOrWhiteSpace(text) && text is not ("[图片]" or "[表情]")
                    ? $"{name}：{text}"
                    : null;
                var results = new List<(string? Caption, string Uri)>(urls.Count);
                for (var i = 0; i < urls.Count; i++)
                {
                    var image = await HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                        media.ProviderName, urls[i], media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_{filePrefix}_{index:D2}_{i:D2}",
                        request => ApplyHeaders(request, GetImageHeaders(media)), PersistLocalFile: onlyAnimated), cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(image.Uri)) continue;
                    if (onlyAnimated && !MediaBitmapDecoder.IsAnimatedImage(image.LocalPath, image.Uri)) continue;
                    results.Add((i == 0 ? caption : null, image.Uri));
                }
                return results.ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BotLog.Warning($"MyParser 评论媒体下载失败: media_id={media.MediaId}, index={index}, error={ex.Message}");
                return Array.Empty<(string? Caption, string Uri)>();
            }
            finally { gate.Release(); }
        })).ConfigureAwait(false);

        var flat = items.SelectMany(batch => batch).Take(30).ToArray();
        if (flat.Length == 0)
        {
            await ReplyNoticeAsync(reply, "未获取到评论媒体", emptyMessage).ConfigureAwait(false);
            return;
        }

        var sentCount = 0;
        foreach (var (caption, uri) in flat)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(caption))
                    await HostServices.SendSegmentsAsync(reply, [new TextSegment(caption), new ImageSegment(uri)]).ConfigureAwait(false);
                else
                    await SendImageAsync(reply, new ImageSegment(uri)).ConfigureAwait(false);
                sentCount++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BotLog.Warning($"MyParser 评论媒体发送失败: media_id={media.MediaId}, index={sentCount}, error={ex.Message}");
            }
        }
        BotLog.Info($"MyParser 评论媒体直发完成: media_id={media.MediaId}, prefix={filePrefix}, sent={sentCount}/{flat.Length}");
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

    private static IReadOnlyList<string> SelectCommentGifUrls(MediaContentBlock block)
    {
        var list = DecodeUrlListAttribute(block.Attributes.GetValueOrDefault("gif_urls"));
        if (list.Count > 0) return list;
        var gifUrl = block.Attributes.GetValueOrDefault("gif_url");
        if (!string.IsNullOrWhiteSpace(gifUrl)) return [gifUrl];
        return SelectCommentImageUrls(block).Where(IsGifMediaUrl).ToArray();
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

    private static bool IsGifMediaUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            || uri.Query.Contains("format=gif", StringComparison.OrdinalIgnoreCase));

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

    private static bool IsAllCommentsKeyword(string text)
    {
        var value = text.Trim();
        return value.Equals("全部", StringComparison.OrdinalIgnoreCase)
            || value.Equals("all", StringComparison.OrdinalIgnoreCase);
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

    private async Task<string?> PrepareCommentsCardAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        if (CardRenderer is null) return null;
        var timer = Stopwatch.StartNew();
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 评论卡片准备开始: provider={media.ProviderId}, media_id={media.MediaId}");
        try
        {
            return await CardRenderer.RenderAsync(media, ProviderCardPurpose.Comments, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser 评论卡片准备失败，回退文本: media_id={media.MediaId}, error={ex.Message}");
            return null;
        }
        finally
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 评论卡片准备结束: media_id={media.MediaId}, elapsed_ms={timer.ElapsedMilliseconds}");
        }
    }

    /// <summary>发送封面卡片，返回卡片消息 ID；没发出去返回 null。</summary>
    private async Task<string?> SendCoverAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken,
        Task<string?>? audioDownload = null)
    {
        if (string.IsNullOrWhiteSpace(media.CoverUrl) && media.Kind != ParsedMediaKind.Live
            && (media.ProviderId != "douyin" || media.Kind != ParsedMediaKind.Track))
            return null;

        var purpose = media.Kind == ParsedMediaKind.Article && media.ProviderId != "heybox" ? ProviderCardPurpose.Article : ProviderCardPurpose.Main;
        var uri = await RenderCardAsync(media, purpose, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(uri)) return null;
        var image = new ImageSegment(uri);
        var sent = media.ProviderId == "bilibili-live" && media.Kind == ParsedMediaKind.Live
            ? await HostServices.SendSegmentsAsync(message, [image, new TextSegment(
                $"📺 播放地址: https://live.bilibili.com/blackboard/activity-player-v3.html?cid={Uri.EscapeDataString(media.MediaId)}&danmaku=0&entrance=0&recommend=0")])
                .ConfigureAwait(false)
            : await SendImageAsync(message, image).ConfigureAwait(false);
        var messageId = MediaDeliveryFailure.EnsureImageSent(sent);
        if (media.ProviderId is ("bilibili" or "bilibili-bangumi") && int.TryParse(media.Attributes.GetValueOrDefault("pages"), out var pageCount))
            RegisterMediaSelection(message, sent, media, pageCount);
        // 网易云卡片上提示「回复 mp3 获取 MP3 文件」：回复卡片和回复语音一样能拿到下载好的原音频。
        if (media.ProviderId == "neteasecloudmusic" && audioDownload is not null)
            RegisterAudioFileReply(message, messageId, media, () => audioDownload);
        if (CanRequestDouyinSoundFile(message, media))
            RegisterDouyinSoundReply(message, messageId, media, audioDownload);
        return messageId;
    }

    private bool CanRequestDouyinSoundFile(MessageEvent message, ParsedMedia media) =>
        !Config.DevelopmentMode && message.Channel.Type is (ChannelType.Group or ChannelType.Direct)
        && media.ProviderId == "douyin" && media.Kind == ParsedMediaKind.Track
        && media.Assets.Any(asset => asset.Kind == MediaAssetKind.Audio);

    private bool CanRequestDouyinMusicVideo(MessageEvent message, ParsedMedia media) =>
        CanRequestDouyinSoundFile(message, media) && message.Channel.Type == ChannelType.Group
        && !string.IsNullOrWhiteSpace(media.CoverUrl);

    private void RegisterDouyinSoundReply(MessageEvent message, string messageId, ParsedMedia media, Task<string?>? audioDownload) =>
        _contentReplies.Register(BotContext.Message, message, messageId, ReplyDownloadSubscriptions.Lifetime,
            reply => IsDouyinMusicVideoReply(reply.GetPlainText())
                ? SendDouyinMusicVideoAsync(reply, media, audioDownload)
                : UploadOriginalAudioAsync(reply, media, () => GetDouyinSoundPathAsync(media, audioDownload, MyParserRuntime.BackgroundCancellationToken)),
            text => text.Trim().Equals("mp3", StringComparison.OrdinalIgnoreCase)
                || CanRequestDouyinMusicVideo(message, media) && IsDouyinMusicVideoReply(text));

    private async Task<string?> GetDouyinSoundPathAsync(ParsedMedia media, Task<string?>? preparedAudio, CancellationToken cancellationToken)
    {
        var path = preparedAudio is null ? null : await preparedAudio.WaitAsync(cancellationToken).ConfigureAwait(false);
        return File.Exists(path) ? path : await DownloadTrackAsync(media, cancellationToken).ConfigureAwait(false);
    }

    internal static bool IsDouyinMusicVideoReply(string text) =>
        string.Equals(text.Trim(), "mp4", StringComparison.OrdinalIgnoreCase);

    private async Task SendDouyinMusicVideoAsync(MessageEvent reply, ParsedMedia media, Task<string?>? preparedAudio)
    {
        if (!CanRequestDouyinMusicVideo(reply, media)) return;
        var cancellationToken = MyParserRuntime.BackgroundCancellationToken;
        if (cancellationToken.IsCancellationRequested) return;
        if (!DouyinMusicVideoGate.Wait(0))
        {
            await ReplyNoticeAsync(reply, "原声视频生成中", "正在生成其他原声 MP4。", "请稍后再试。").ConfigureAwait(false);
            return;
        }

        var stage = MediaDeliveryStage.Download;
        try
        {
            var audioPath = preparedAudio is { IsCompletedSuccessfully: true } ? preparedAudio.Result : null;
            if (!File.Exists(audioPath))
                audioPath = await DownloadTrackAsync(media, cancellationToken).ConfigureAwait(false);
            if (!File.Exists(audioPath)) throw new FileNotFoundException("没有取得抖音原声文件。");

            var image = await HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                media.ProviderName, media.CoverUrl!, media.SourceUrl, $"douyin_{media.MediaId}_cover",
                PersistLocalFile: true), cancellationToken).ConfigureAwait(false);
            if (!File.Exists(image.LocalPath)) throw new FileNotFoundException("没有取得抖音原声封面。");

            stage = MediaDeliveryStage.Prepare;
            var path = await HostServices.CreateStillImageVideoWithAudioAsync(Config, image.LocalPath!, audioPath!,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            stage = MediaDeliveryStage.Upload;
            await HostServices.UploadLocalVideoFileAsync(Config, reply, path, media.ProviderName, media.MediaId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser 抖音原声 MP4 投递失败: media_id={media.MediaId}, error={ex.Message}");
            await ReportFailureAsync(reply, ProviderFailureKind.MediaDelivery,
                new MediaDeliveryFailure(stage, ex), $"media_id={media.MediaId}").ConfigureAwait(false);
        }
        finally
        {
            DouyinMusicVideoGate.Release();
        }
    }

    /// <summary>10 分钟内回复这条消息「mp3」（或 dl）上传下载好的原音频文件。</summary>
    private void RegisterAudioFileReply(MessageEvent message, string messageId, ParsedMedia media, Func<Task<string?>> pathProvider)
        => _audioDownloads.Register(BotContext.Message, message, messageId, ReplyDownloadSubscriptions.Lifetime,
            reply => UploadOriginalAudioAsync(reply, media, pathProvider));

    private async Task UploadOriginalAudioAsync(MessageEvent reply, ParsedMedia media, Func<Task<string?>> pathProvider)
    {
        string? path = null;
        try
        {
            path = await pathProvider().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(path)) throw new FileNotFoundException("音频还没有下载完成。");
            await HostServices.UploadLocalFileAsync(Config, reply, path,
                media.ProviderName, media.MediaId, preferBase64: Config.FileProtocol == 0).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (MyParserRuntime.BackgroundCancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            BotLog.Warning($"MyParser {media.ProviderName} 原音频上传失败: media_id={media.MediaId}, error={error.Message}");
            var (title, description, hint) = File.Exists(path)
                ? ("音频文件上传失败", "已取得音频文件，但文件上传未完成。", "请稍后重试。")
                : media.ProviderId == "neteasecloudmusic"
                    ? ("音频缓存已过期", "未找到可用的歌曲音频缓存。", "请重新解析歌曲后再回复 mp3。")
                    : ("未取得音频文件", "音频文件尚未准备好或缓存已失效。", "请重新解析后再回复 mp3。");
            await ReplyNoticeAsync(reply, title, description, hint).ConfigureAwait(false);
        }
    }

    private void RegisterMediaSelection(MessageEvent source, SentMessage sent, ParsedMedia media, int pageCount)
    {
        if (!sent.IsSuccess) return;
        var messages = _replyPreviewHandler is null ? null : BotContext.Message;
        if (media.ProviderId == "bilibili-bangumi")
        {
            var urls = Enumerable.Range(1, Math.Max(0, pageCount))
                .Select(index => media.Attributes.GetValueOrDefault($"episode_url_{index}", string.Empty)).ToArray();
            BilibiliMultiPageReplyCache.RegisterSelections(source, sent.MessageId, urls, messages, _replyPreviewHandler);
        }
        else BilibiliMultiPageReplyCache.Register(source, sent.MessageId, media.MediaId, pageCount, messages, _replyPreviewHandler);
    }

    public override void Dispose()
    {
        if (ProviderId is "bilibili" or "bilibili-bangumi") BilibiliMultiPageReplyCache.Clear();
        _audioDownloads.Dispose();
        _contentReplies.Dispose();
        base.Dispose();
    }

    private async Task<string?> RenderCardAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken)
    {
        if (CardRenderer is not null)
        {
            try
            {
                var custom = await CardRenderer.RenderAsync(media, purpose, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(custom)) return custom;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                BotLog.Warning($"MyParser {media.ProviderName} 专属卡片渲染失败，回退统一卡片: media_id={media.MediaId}, error={ex.Message}");
            }
        }

        return await _cardRenderer.RenderAsync(media, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string FileUri, string LocalPath)> DownloadVideoAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        var videos = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Video).ToArray();
        var audios = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Audio).ToArray();
        if (videos.Length == 0)
            throw new InvalidOperationException("解析结果标记为视频，但没有可下载的视频流。");
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 视频投递开始: provider={media.ProviderId}, media_id={media.MediaId}");
        if (PrimaryProvider is IParseProviderWithParser parserProvider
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
            return await NetworkRetry.ExecuteAsync(token => HostServices.DownloadMuxedProviderVideoAsync(Config, request, token),
                Config.NetworkRetryCount, cancellationToken).ConfigureAwait(false);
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
            return await NetworkRetry.ExecuteAsync(token => HostServices.DownloadProviderVideoAsync(Config, request, token),
                Config.NetworkRetryCount, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> SendVideoAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken,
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
            var segment = await HostServices.BuildLocalVideoSegmentAsync(Config,
                new ProviderLocalVideoSegmentRequest(media.ProviderName, media.MediaId, localPath, fileUri, media.CoverUrl)
                {
                    VideoWidth = video?.Width ?? 0,
                    VideoHeight = video?.Height ?? 0,
                },
                cancellationToken).ConfigureAwait(false);

            stage = MediaDeliveryStage.Send;
            var sent = await HostServices.SendSegmentsAsync(message, [segment.Segment]).ConfigureAwait(false);
            if (!sent.IsSuccess)
                throw new InvalidOperationException("适配器报告视频发送失败。");
            if (string.IsNullOrWhiteSpace(sent.MessageId))
            {
                stage = MediaDeliveryStage.Unconfirmed;
                throw new InvalidOperationException("视频发送没有返回消息 ID。");
            }

            if (Config.IsVideoFileUploadEnabled() && !Config.UploadVideoAsFileOnlyOnVideoSendFailure)
            {
                stage = MediaDeliveryStage.Upload;
                await HostServices.UploadLocalVideoFileAsync(Config, message, localPath, media.ProviderName, media.MediaId).ConfigureAwait(false);
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ex is IProviderClassifiedException { FailureKind: ProviderFailureKind.AuthenticationRequired })
            {
                throw;
            }

            BotLog.Warning($"MyParser {media.ProviderName} 视频投递失败: media_id={media.MediaId}, error={ex.Message}");
            var fallbackUploadFailed = false;
            if (Config.IsVideoFileUploadEnabled() && !string.IsNullOrWhiteSpace(localPath))
            {
                try
                {
                    var upload = await HostServices.UploadLocalVideoFileAsync(Config, message, localPath, media.ProviderName, media.MediaId).ConfigureAwait(false);
                    await ReplyAsync(message, $"视频已解析，VideoSegment 发送失败，已回退上传文件：{upload}").ConfigureAwait(false);
                    await ReactAsync(message, "426", ReactionPlatformName).ConfigureAwait(false);
                    return true;
                }
                catch (Exception uploadException)
                {
                    fallbackUploadFailed = true;
                    BotLog.Warning($"MyParser {media.ProviderName} 视频文件回退上传失败: media_id={media.MediaId}, error={uploadException.Message}");
                }
            }

            await ReportFailureAsync(message, ProviderFailureKind.MediaDelivery,
                new MediaDeliveryFailure(stage, ex, fallbackUploadFailed), $"media_id={media.MediaId}").ConfigureAwait(false);
            await ReactAsync(message, "9", ReactionPlatformName).ConfigureAwait(false);
            return false;
        }
    }

    private async Task<string?> DownloadTrackAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        var audio = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Audio);
        if (audio is null) return null;
        var request = new ProviderAudioDownloadRequest(
            media.ProviderId, media.ProviderName, media.MediaId,
            audio.CacheKey ?? $"{media.ProviderId}:{media.MediaId}", audio.Url,
            audio.DownloadDirectory, audio.FileNamePrefix ?? media.Title ?? media.MediaId,
            audio.FileExtension, CreateRequestFactory(audio), "media_id");
        var (_, localPath) = await NetworkRetry.ExecuteAsync(token => HostServices.DownloadProviderAudioAsync(Config, request, token),
            Config.NetworkRetryCount, cancellationToken).ConfigureAwait(false);
        return localPath;
    }

    /// <summary>提前编码 Silk 语音（QQ）。</summary>
    private async Task<IReadOnlyList<RecordOutgoingSegment>> PrepareTrackSegmentsAsync(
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

    /// <summary>语音三级兜底：原音频直接发语音 → 需要的地方编码 Silk → 都不行上传原 MP3 文件。</summary>
    private async Task<bool> SendTrackAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken,
        string? existingPath = null, Task<string?>? preparedDownload = null,
        Task<IReadOnlyList<RecordOutgoingSegment>>? preparedRecords = null)
    {
        var audio = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Audio);
        if (audio is null) return true;

        var stage = MediaDeliveryStage.Download;
        try
        {
            var localAudioPath = existingPath ?? await (preparedDownload ?? DownloadTrackAsync(media, cancellationToken)).ConfigureAwait(false)
                ?? throw new InvalidOperationException("音频下载未生成本地文件。");
            Action<string>? onVoiceSent = null;
            if (media.ProviderId == "neteasecloudmusic")
                onVoiceSent = messageId => RegisterAudioFileReply(message, messageId, media, () => Task.FromResult<string?>(localAudioPath));
            else if (CanRequestDouyinSoundFile(message, media))
                onVoiceSent = messageId => RegisterDouyinSoundReply(message, messageId, media, Task.FromResult<string?>(localAudioPath));
            stage = MediaDeliveryStage.AudioDelivery;
            var level = await VoiceSender.SendAsync(message, CreateVoicePackage(media, localAudioPath, preparedRecords, onVoiceSent),
                cancellationToken).ConfigureAwait(false);
            if (level == VoiceDeliveryLevel.File) await ReactAsync(message, "426", ReactionPlatformName).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {media.ProviderName} 音频投递失败: media_id={media.MediaId}, error={ex.Message}");
            await ReportFailureAsync(message, ProviderFailureKind.MediaDelivery,
                new MediaDeliveryFailure(stage, ex), $"media_id={media.MediaId}").ConfigureAwait(false);
            await ReactAsync(message, "9", ReactionPlatformName).ConfigureAwait(false);
            return false;
        }
    }

    private async Task SendArticleForwardAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken)
    {
        // 只能走长图的平台用文章长图兜底，长图里画不了视频，就不提前下载正文视频了。
        var downloadVideos = ForwardSender.PredictLevel(message) < ForwardDeliveryLevel.LongImage;
        using var gate = new SemaphoreSlim(4);
        var nodes = await Task.WhenAll(media.Content.Select(async (block, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var segments = new List<MessageSegment>();
                if (block.Kind == MediaContentKind.Image && !string.IsNullOrWhiteSpace(block.Url))
                {
                    var image = await HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                        media.ProviderName, block.Url, media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_article_{index}",
                        request => ApplyHeaders(request, GetImageHeaders(media)), PersistLocalFile: false), cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(image.Uri)) segments.Add(new ImageSegment(image.Uri));
                    else segments.Add(new TextSegment($"图片：{block.Url}"));
                    if (!string.IsNullOrWhiteSpace(block.Caption)) segments.Add(new TextSegment(block.Caption));
                }
                else if (block.Kind == MediaContentKind.Video && !string.IsNullOrWhiteSpace(block.Url))
                {
                    var video = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Video && asset.Url == block.Url);
                    if (video is not null && Config.IsVideoDeliveryEnabled() && downloadVideos)
                    {
                        var (fileUri, path) = await DownloadVideoAsync(media with { Kind = ParsedMediaKind.Video, Assets = [video] }, cancellationToken).ConfigureAwait(false);
                        var local = await HostServices.BuildLocalVideoSegmentAsync(Config,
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
        if (content.Length == 0) return;
        cancellationToken.ThrowIfCancellationRequested();
        var defaultArticleTitle = media.ProviderId == "douyin" ? "抖音文章" : "小黑盒文章";
        var title = string.IsNullOrWhiteSpace(media.Title) ? defaultArticleTitle : TextPreviewFormatter.TrimLine(media.Title, 48);
        var preview = media.Content.Where(block => !string.IsNullOrWhiteSpace(block.Text)).Take(3)
            .Select(block => TextPreviewFormatter.TrimLine(block.Text!, 48)).ToArray();
        // 不支持合并转发、也不能一条发多图的平台，第 3 级用文章长图（含正文排版），比通用长图好看。
        await ForwardSender.SendAsync(message, new ForwardPackage(content, title)
        {
            Preview = preview, Summary = $"共 {content.Length} 条", Prompt = defaultArticleTitle,
            ProviderId = media.ProviderId, MediaId = media.MediaId,
            RenderLongImageAsync = token => CardRenderer is null
                ? Task.FromResult<string?>(null)
                : CardRenderer.RenderAsync(media, ProviderCardPurpose.Article, token),
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>B 站动态：卡片之后把全部原图按聊天记录发出（QQ 合并转发，其他平台逐级兜底；最后一级挂在卡片上回复「原图」）。</summary>
    private async Task SendDynamicImagesAsync(MessageEvent message, ParsedMedia media, string? cardMessageId, CancellationToken cancellationToken)
    {
        var urls = media.Content.Where(block => block.Kind == MediaContentKind.Image && !string.IsNullOrWhiteSpace(block.Url))
            .Select(block => block.Url!).Distinct(StringComparer.Ordinal).ToArray();
        if (urls.Length == 0) return;
        using var gate = new SemaphoreSlim(4);
        var senderName = string.IsNullOrWhiteSpace(media.AuthorName) ? media.ProviderName : media.AuthorName!;
        var nodes = await Task.WhenAll(urls.Select(async (url, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var image = await HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                    media.ProviderName, url, media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_original_{index:D2}",
                    request => ApplyHeaders(request, GetImageHeaders(media)), PersistLocalFile: false), cancellationToken).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(image.Uri)
                    ? null
                    : new OutgoingForwardedMessage(message.Sender.Id, senderName, [new ImageSegment(image.Uri)]);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                BotLog.Warning($"MyParser 动态原图下载失败: media_id={media.MediaId}, index={index}, error={ex.Message}");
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
            Summary = $"共 {content.Length} 张", Prompt = "哔哩哔哩动态",
            ProviderId = media.ProviderId, MediaId = media.MediaId,
            Platform = MediaCardPlatform.Bilibili,
            ReplyAnchorMessageId = cardMessageId,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendContentAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken)
    {
        foreach (var block in media.Content)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (block.Kind == MediaContentKind.Image)
            {
                await SendRemoteImageAsync(message, block.Url, block.Caption, media, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (block.Kind == MediaContentKind.Video)
            {
                var video = media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Video
                    && string.Equals(asset.Url, block.Url, StringComparison.Ordinal));
                if (video is not null && Config.IsVideoDeliveryEnabled())
                {
                    var videoMedia = media with { Kind = ParsedMediaKind.Video, Assets = [video] };
                    if (!await SendVideoAsync(message, videoMedia, cancellationToken).ConfigureAwait(false))
                    {
                        await ReplyAsync(message, block.Url).ConfigureAwait(false);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(block.Url))
                {
                    await ReplyAsync(message, $"正文视频：{block.Url}").ConfigureAwait(false);
                }

                continue;
            }

            var text = block.Attributes.GetValueOrDefault("category") == "comment"
                ? $"{block.Caption}: {block.Text}"
                : block.Kind == MediaContentKind.Heading ? $"【{block.Text}】" : block.Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                await ReplyAsync(message, text).ConfigureAwait(false);
            }
        }
    }

    private sealed record PreparedGalleryItem(string? ImageUri, string? ImagePath, string? VideoPath);

    private async Task<string?> DownloadGalleryMusicAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        try { return await DownloadTrackAsync(media, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser 抖音图文音乐预下载失败: media_id={media.MediaId}, error={ex.Message}");
            return null;
        }
    }

    private async Task<PreparedGalleryItem[]> PrepareGalleryAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        var images = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Image).ToArray();
        using var slots = new SemaphoreSlim(4);
        var tasks = images.Select(async (image, index) =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var livePhotoUrl = media.Attributes.GetValueOrDefault($"gallery_live_photo_{index}");
                var isLivePhoto = Config.IsVideoDeliveryEnabled() && !string.IsNullOrWhiteSpace(livePhotoUrl);
                var imageTask = HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                    media.ProviderName, image.Url, media.SourceUrl, $"{image.FileNamePrefix ?? "image"}_{media.MediaId}_{index + 1:D2}",
                    request => ApplyHeaders(request, image.RequestHeaders), PersistLocalFile: isLivePhoto), cancellationToken);
                var videoTask = isLivePhoto
                    ? DownloadGalleryLivePhotoAsync(media, image, livePhotoUrl!, index, cancellationToken)
                    : Task.FromResult<string?>(null);
                await Task.WhenAll(imageTask, videoTask).ConfigureAwait(false);
                var result = await imageTask.ConfigureAwait(false);
                return new PreparedGalleryItem(result.Uri, result.LocalPath, await videoTask.ConfigureAwait(false));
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
            var (_, path) = await NetworkRetry.ExecuteAsync(token => HostServices.DownloadProviderVideoAsync(Config, request, token),
                Config.NetworkRetryCount, cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser Live Photo 下载失败，回退图片: media_id={media.MediaId}, index={index}, error={ex.Message}");
            return null;
        }
    }

    private async Task SendGalleryAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken,
        Task<PreparedGalleryItem[]>? preparedGallery = null, Task<string?>? preparedMusic = null,
        Task<IReadOnlyList<RecordOutgoingSegment>>? preparedRecords = null)
    {
        var images = media.Assets.Where(asset => asset.Kind == MediaAssetKind.Image).ToArray();
        var galleryMessages = new List<OutgoingForwardedMessage>();
        var senderId = message.Sender.Id;
        var senderName = string.IsNullOrWhiteSpace(media.AuthorName) ? "抖音图文" : media.AuthorName!;
        var audio = media.ProviderId == "douyin"
            ? media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Audio)
            : null;
        var galleryTask = preparedGallery ?? PrepareGalleryAsync(media, cancellationToken);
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
                    var loopCount = media.ProviderId == "douyin" &&
                        media.Attributes.GetValueOrDefault($"gallery_clip_type_{index}") == "4" ? 1 : 3;
                    videoPath = await HostServices.BuildLivePhotoVideoAsync(Config,
                        new ProviderLivePhotoVideoRequest(videoPath, item.ImagePath, musicPath, loopCount), cancellationToken).ConfigureAwait(false);
                    merged = musicPath is not null;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    BotLog.Warning($"MyParser Live Photo 循环或配乐处理失败，保留原始动态视频: media_id={media.MediaId}, index={index}, error={ex.Message}");
                }

                var thumbUri = item.ImagePath is not null ? new Uri(item.ImagePath).AbsoluteUri : item.ImageUri;
                var segment = await HostServices.BuildLocalVideoSegmentAsync(Config,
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

        var gallerySendTimer = Stopwatch.StartNew();
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 图文媒体发送开始: media_id={media.MediaId}, count={galleryMessages.Count}");
        if (galleryMessages.Count == 1)
        {
            var sent = await HostServices.SendSegmentsAsync(message, galleryMessages[0].Segments).ConfigureAwait(false);
            if (hasStaticImages)
                MediaDeliveryFailure.EnsureImageSent(sent);
            else if (!sent.IsSuccess || string.IsNullOrWhiteSpace(sent.MessageId))
                throw new MediaDeliveryFailure(MediaDeliveryStage.Send, new IOException(sent.ErrorMessage));
        }
        else if (galleryMessages.Count > 1)
        {
            var title = string.IsNullOrWhiteSpace(media.Title) ? media.ProviderName : TextPreviewFormatter.TrimLine(media.Title, 48);
            var preview = images.Take(4).Select((_, index) => $"图片 {index + 1}").ToArray();
            var delivery = await ForwardSender.SendAsync(message, new ForwardPackage(galleryMessages, title)
            {
                Preview = preview, Summary = $"共 {galleryMessages.Count} 张", Prompt = media.ProviderName,
                ProviderId = media.ProviderId, MediaId = media.MediaId,
                Platform = media.ProviderId == "douyin" ? MediaCardPlatform.Douyin : null,
                // 图集是主内容：合并转发 → 单条多图 → 长图，不做回复获取。
                ReplyOnDemand = false,
            }, cancellationToken).ConfigureAwait(false);
            if (delivery == ForwardDeliveryLevel.Nothing)
            {
                if (hasStaticImages) throw MediaDeliveryFailure.Image();
                throw new MediaDeliveryFailure(MediaDeliveryStage.Send, new IOException("图文视频发送失败。"));
            }
        }

        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 图文媒体发送完成: media_id={media.MediaId}, elapsed_ms={gallerySendTimer.ElapsedMilliseconds}");
        if (audio is not null && (!musicMerged || hasStaticImages || hasUnmergedVideo))
            await SendTrackAsync(message, media, cancellationToken, await musicTask.ConfigureAwait(false),
                preparedRecords: preparedRecords).ConfigureAwait(false);
    }

    private async Task SendCollectionAsync(MessageEvent message, ParsedMedia media)
    {
        foreach (var asset in media.Assets)
        {
            if (!string.IsNullOrWhiteSpace(asset.Url))
            {
                await ReplyAsync(message, $"{asset.Label ?? "条目"}：{asset.Url}").ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> SendLiveInfoAsync(MessageEvent message, ParsedMedia media, CancellationToken cancellationToken)
    {
        var streams = media.Assets.Where(asset => asset.Kind == MediaAssetKind.LiveStream).ToArray();
        if (streams.Length == 0)
        {
            return true;
        }

        if (!Config.IsBilibiliLiveReplayEnabled()) return true;

        string? localPath = null;
        var stage = MediaDeliveryStage.LiveClip;

        try
        {
            var replayStreams = streams.Select(asset => new ProviderLiveReplayStream(
                asset.Protocol, asset.Format, asset.Codec, asset.QualityId, asset.CdnIndex, asset.Url)).ToArray();
            var selected = streams[0];
            var request = new ProviderLiveReplayClipDownloadRequest(
                media.ProviderId, media.ProviderName, media.MediaId, selected.DownloadDirectory, replayStreams,
                CreateRequestFactory(selected), CreateRequestFactory(selected), GetLiveStreamRank, "room_id");
            var clip = await HostServices.DownloadLiveReplayClipAsync(Config, request, cancellationToken).ConfigureAwait(false);
            localPath = clip.LocalPath;
            stage = MediaDeliveryStage.Prepare;
            var video = await HostServices.BuildLocalVideoSegmentAsync(Config,
                new ProviderLocalVideoSegmentRequest(media.ProviderName, media.MediaId, clip.LocalPath, clip.FileUri, media.CoverUrl, "room_id"),
                cancellationToken).ConfigureAwait(false);

            stage = MediaDeliveryStage.Send;
            var sent = await HostServices.SendSegmentsAsync(message, [video.Segment]).ConfigureAwait(false);
            if (!sent.IsSuccess)
                throw new InvalidOperationException("适配器报告直播回看片段发送失败。");
            if (string.IsNullOrWhiteSpace(sent.MessageId))
            {
                stage = MediaDeliveryStage.Unconfirmed;
                throw new InvalidOperationException("直播回看片段发送没有返回消息 ID。");
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {media.ProviderName} 直播回看片段投递失败: room_id={media.MediaId}, error={ex.Message}");
            var fallbackUploadFailed = false;
            if (Config.IsVideoFileUploadEnabled() && !string.IsNullOrWhiteSpace(localPath))
            {
                try
                {
                    var upload = await HostServices.UploadLocalVideoFileAsync(Config, message, localPath, media.ProviderName, media.MediaId).ConfigureAwait(false);
                    await ReplyAsync(message, $"直播回看片段已回退为文件上传：{upload}").ConfigureAwait(false);
                    return true;
                }
                catch (Exception uploadException)
                {
                    fallbackUploadFailed = true;
                    BotLog.Warning($"MyParser {media.ProviderName} 直播回看片段文件上传失败: room_id={media.MediaId}, error={uploadException.Message}");
                }
            }

            await ReportFailureAsync(message, ProviderFailureKind.MediaDelivery,
                new MediaDeliveryFailure(stage, ex, fallbackUploadFailed), $"room_id={media.MediaId}; feature=live-replay").ConfigureAwait(false);
            await ReactAsync(message, "9", ReactionPlatformName).ConfigureAwait(false);
            return false;
        }
    }

    private int GetLiveStreamRank(ProviderLiveReplayStream stream) =>
        (Config.BilibiliBlockPcdn && global::MyParser.Provider.BiliBili.Infrastructure.BilibiliCdnPolicy.IsPcdnUrl(stream.Url) ? 1000 : 0)
        + ((stream.Protocol, stream.Format, stream.Codec) switch
    {
        ("http_hls", "fmp4", "avc") => 0,
        ("http_hls", "ts", "avc") => 1,
        ("http_stream", "flv", "avc") => 2,
        ("http_hls", "fmp4", "hevc") => 3,
        ("http_hls", "ts", "hevc") => 4,
        ("http_stream", "flv", "hevc") => 5,
        ("http_hls", "fmp4", "av1") => 6,
        _ => 99,
    });

    private async Task SendRemoteImageAsync(MessageEvent message, string? url, string? label, ParsedMedia media, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var result = await HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                media.ProviderName, url, media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_image",
                request => ApplyHeaders(request, GetImageHeaders(media)), PersistLocalFile: false), cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.Uri)) await SendImageAsync(message, new ImageSegment(result.Uri)).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(label)) await ReplyAsync(message, label).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {media.ProviderName} 正文图片发送失败: media_id={media.MediaId}, error={ex.Message}");
        }
    }

    private static ProviderMuxedMediaStream ToMuxedStream(MediaAsset asset) =>
        new(asset.QualityId.ToString(), asset.Url, asset.BackupUrls, asset.QualityId, asset.Label ?? string.Empty,
            asset.Width, asset.Height, asset.FrameRate, asset.Codec, asset.Kind == MediaAssetKind.Audio);

    private static Func<HttpMethod, string, string?, HttpRequestMessage> CreateRequestFactory(MediaAsset asset) =>
        (method, url, range) =>
        {
            var request = new HttpRequestMessage(method, url);
            ApplyHeaders(request, asset.RequestHeaders);
            if (string.IsNullOrWhiteSpace(asset.RequestHeaders.GetValueOrDefault("Referer")) && !string.IsNullOrWhiteSpace(asset.Referer))
            {
                request.Headers.TryAddWithoutValidation("Referer", asset.Referer);
            }
            if (!string.IsNullOrWhiteSpace(range)) request.Headers.TryAddWithoutValidation("Range", range);
            return request;
        };

    private static IReadOnlyDictionary<string, string> GetCoverHeaders(ParsedMedia media) =>
        media.Assets.FirstOrDefault(asset => asset.Kind == MediaAssetKind.Image)?.RequestHeaders ?? new Dictionary<string, string>();

    private static IReadOnlyDictionary<string, string> GetImageHeaders(ParsedMedia media) => GetCoverHeaders(media);

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (key, value) in headers)
        {
            if (string.Equals(key, "Referer", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out var referer))
            {
                request.Headers.Referrer = referer;
            }
            else
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }
    }
}
