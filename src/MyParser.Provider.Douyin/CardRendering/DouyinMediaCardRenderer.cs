using Shirobot.Plugin.MyParser.CardRendering;
using Avalonia.Media.Imaging;
using System.Collections.Concurrent;
using System.Globalization;
using MyParser.Provider.Douyin.Views;
using MyParser.Provider.Heybox.Views;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Views;

namespace MyParser.Provider.Douyin;

internal sealed class DouyinMediaCardRenderer(ProviderCardRenderContext context) : IProviderArticleCardRenderer
{
    public async Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default)
    {
        if (purpose == ProviderCardPurpose.Article && media.Kind == ParsedMediaKind.Article)
        {
            return (await RenderArticleAsync(media, maxPages: 1, cancellationToken).ConfigureAwait(false))[0];
        }

        if (purpose == ProviderCardPurpose.Comments)
        {
            return await RenderCommentsAsync(media, cancellationToken).ConfigureAwait(false);
        }

        if (purpose != ProviderCardPurpose.Main || media.Kind is not (ParsedMediaKind.Video or ParsedMediaKind.Gallery or ParsedMediaKind.Article or ParsedMediaKind.Track or ParsedMediaKind.Live)) return null;

        Bitmap? cover = null;
        Bitmap? avatar = null;
        try
        {
            var avatarUrl = media.Attributes.GetValueOrDefault("author_avatar_url");
            if (media.Kind is ParsedMediaKind.Track or ParsedMediaKind.Live)
            {
                cover = await LoadOptionalImageAsync(media.CoverUrl, media, "cover", cancellationToken).ConfigureAwait(false);
                avatar = await LoadOptionalImageAsync(avatarUrl, media, "avatar", cancellationToken, avatarSize: 32).ConfigureAwait(false);
            }
            else
            {
                cover = await LoadImageAsync(media.CoverUrl, media, "cover", cancellationToken).ConfigureAwait(false);
                avatar = await LoadImageAsync(avatarUrl, media, "avatar", cancellationToken, avatarSize: 32).ConfigureAwait(false);
            }
            var model = media.Kind == ParsedMediaKind.Track
                ? CreateMusicViewModel(media, cover, avatar, !context.Config.DevelopmentMode)
                : CreateViewModel(media, cover, avatar);
            return await context.HostServices.RenderCardUriAsync<MediaCard>(model, media.ProviderId, media.MediaId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            cover?.Dispose();
            avatar?.Dispose();
        }
    }

    internal static MediaCardViewModel CreateViewModel(ParsedMedia media, Bitmap? cover, Bitmap? avatar)
    {
        if (media.Kind == ParsedMediaKind.Track) return CreateMusicViewModel(media, cover, avatar, allowFileReplies: true);
        if (media.Kind == ParsedMediaKind.Live) return CreateLiveViewModel(media, cover, avatar);
        var isArticle = media.Kind == ParsedMediaKind.Article;
        var isGallery = media.Kind == ParsedMediaKind.Gallery;
        var imageCount = media.Assets.Count(asset => asset.Kind == MediaAssetKind.Image);
        var badgeText = isArticle
            ? "文章"
            : isGallery
                ? (imageCount > 0 ? $"{imageCount} 张" : "图文")
                : long.TryParse(Value(media, "duration_ms"), out var durationMs) && durationMs > 0
                    ? MediaCardViewModel.FormatDuration(TimeSpan.FromMilliseconds(durationMs))
                    : string.Empty;

        var metaParts = new List<string>();
        if (long.TryParse(Value(media, "create_time"), out var timestamp) && timestamp > 0)
        {
            metaParts.Add(DateTimeOffset.FromUnixTimeSeconds(timestamp).ToOffset(TimeSpan.FromHours(8))
                .ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " 发布");
        }
        metaParts.Add(isArticle ? "文章" : isGallery ? "图文" : "视频");
        if (!string.IsNullOrWhiteSpace(media.MediaId)) metaParts.Add(media.MediaId);

        var title = string.IsNullOrWhiteSpace(media.Title) ? "抖音作品" : media.Title.Trim();
        var description = media.Description?.Trim() ?? string.Empty;
        if (description == title || title.StartsWith(description, StringComparison.Ordinal)) description = string.Empty;

        var authorMeta = new List<string>();
        if (long.TryParse(Value(media, "author_followers"), out var followers) && followers > 0)
            authorMeta.Add("粉丝 " + MediaCardViewModel.FormatCount(followers.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var region = Value(media, "author_region");
        if (!string.IsNullOrWhiteSpace(region))
            authorMeta.Add(region.StartsWith("IP属地", StringComparison.Ordinal) ? region[4..].TrimStart('：', ':', ' ') : region);

        var music = string.Join(" - ", new[] { Value(media, "music_title"), Value(media, "music_author") }
            .Where(part => !string.IsNullOrWhiteSpace(part)));

        return new MediaCardViewModel
        {
            Platform = MediaCardPlatform.Douyin,
            Cover = cover,
            Avatar = avatar,
            BadgeText = badgeText,
            BadgeIcon = isArticle || isGallery ? MediaCardIcons.Image : MediaCardIcons.Play,
            Title = title,
            Meta = string.Join(" · ", metaParts),
            Description = description,
            DescriptionMaxLines = 6,
            Tags = media.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => "#" + tag.Trim().TrimStart('#')).Distinct().ToArray(),
            Metrics =
            [
                new(MediaCardIcons.Heart, "点赞", MediaCardViewModel.FormatCount(Value(media, "likes"))),
                new(MediaCardIcons.Comment, "评论", MediaCardViewModel.FormatCount(Value(media, "comments"))),
                new(MediaCardIcons.Star, "收藏", MediaCardViewModel.FormatCount(Value(media, "collects"))),
                new(MediaCardIcons.Share, "分享", MediaCardViewModel.FormatCount(Value(media, "shares"))),
            ],
            ExtraIcon = MediaCardIcons.Music,
            ExtraText = music,
            AuthorName = media.AuthorName ?? "未知用户",
            AuthorMeta = string.Join(" · ", authorMeta),
        };
    }

    private static MediaCardViewModel CreateLiveViewModel(ParsedMedia media, Bitmap? cover, Bitmap? avatar)
    {
        var live = Value(media, "live_status") == "1";
        var meta = "房间号 " + Value(media, "room_id");
        var metrics = new List<MediaCardMetric>();
        if (live && Value(media, "audience_count") is { Length: > 0 } audience)
            metrics.Add(new(MediaCardIcons.Fire, "在线观众", MediaCardViewModel.FormatCount(audience)));
        if (live && DateTimeOffset.TryParse(Value(media, "live_start"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
        {
            meta += " · " + start.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + " 开播";
            var elapsed = DateTimeOffset.UtcNow - start;
            if (elapsed > TimeSpan.Zero)
                metrics.Add(new(MediaCardIcons.Clock, "已播", $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"));
        }
        return new MediaCardViewModel
        {
            Platform = MediaCardPlatform.Douyin, Cover = cover, Avatar = avatar,
            BadgeText = live ? "直播中" : "未开播", BadgeIcon = live ? MediaCardIcons.Waveform : MediaCardIcons.Clock,
            Title = string.IsNullOrWhiteSpace(media.Title) ? "抖音直播" : media.Title,
            Meta = meta, Description = string.Empty, Tags = media.Tags, Metrics = metrics,
            AuthorName = string.IsNullOrWhiteSpace(media.AuthorName) ? "主播" : media.AuthorName,
            AuthorMeta = long.TryParse(Value(media, "author_followers"), out var followers) && followers > 0
                ? "粉丝 " + MediaCardViewModel.FormatCount(Value(media, "author_followers")) : "主播",
        };
    }

    private static MediaCardViewModel CreateMusicViewModel(ParsedMedia media, Bitmap? cover, Bitmap? avatar, bool allowFileReplies)
    {
        var metrics = new List<MediaCardMetric>();
        AddMetric(MediaCardIcons.Music, "使用人数", "music_user_count");
        AddMetric(MediaCardIcons.Star, "收藏数", "music_collect_count");
        AddMetric(MediaCardIcons.Image, "素材使用数", "music_material_use_count");
        var description = new List<string>();
        if (Value(media, "music_album") is { Length: > 0 } album) description.Add($"专辑：{album}");
        if (Value(media, "music_artists") is { Length: > 0 } artists) description.Add($"艺人：{artists}");
        var hasAudio = media.Assets.Any(asset => asset.Kind == MediaAssetKind.Audio);
        var format = hasAudio ? "纯音频" : "暂无可用音频";
        return new MediaCardViewModel
        {
            Platform = MediaCardPlatform.Douyin,
            Cover = cover,
            Avatar = avatar,
            BadgeText = Value(media, "music_is_original_sound") == "true" ? "原声" : "音乐",
            BadgeIcon = MediaCardIcons.Music,
            Title = string.IsNullOrWhiteSpace(media.Title) ? "抖音声音" : media.Title,
            Meta = long.TryParse(Value(media, "duration_ms"), NumberStyles.None, CultureInfo.InvariantCulture, out var duration)
                   && duration is > 0 and <= int.MaxValue * 1000L
                ? $"{MediaCardViewModel.FormatDuration(TimeSpan.FromMilliseconds(duration))} · {format}"
                : format,
            Description = string.Join("\n", description),
            AuthorName = media.AuthorName ?? string.Empty,
            AuthorMeta = string.Empty,
            Tags = [],
            Metrics = metrics,
            ExtraIcon = MediaCardIcons.Music,
            ExtraText = allowFileReplies && hasAudio ? "回复 mp3 获取原音频" : string.Empty,
        };

        void AddMetric(string icon, string label, string key)
        {
            if (long.TryParse(Value(media, key), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                metrics.Add(new(icon, label, count.ToString("N0", CultureInfo.InvariantCulture)));
        }
    }

    private async Task<string?> RenderCommentsAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        var blocks = media.Content.Where(block => block.Attributes.GetValueOrDefault("category") == "comment").Take(30).ToArray();
        if (blocks.Length == 0) return null;
        var bitmaps = new ConcurrentBag<Bitmap>();
        var animatedByName = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            var coverTask = LoadOptionalImageAsync(media.CoverUrl, media, "cover", cancellationToken);
            var comments = await CommentCardLoader.LoadItemsAsync(blocks, bitmaps,
                (url, name, size, token) => LoadOptionalImageAsync(url, media, name, token, size, animatedByName), cancellationToken).ConfigureAwait(false);
            foreach (var item in comments)
            {
                if (animatedByName.TryGetValue($"comment_{item.Floor}_image", out var isAnimated))
                    item.IsGif = isAnimated;
                for (var replyIndex = 0; replyIndex < item.ReplyPreviews.Count; replyIndex++)
                {
                    if (animatedByName.TryGetValue($"comment_{item.Floor}_reply_{replyIndex + 1}_image", out var isReplyAnimated))
                        item.ReplyPreviews[replyIndex].IsGif = isReplyAnimated;
                }
            }
            var cover = await coverTask.ConfigureAwait(false);
            if (cover is not null) bitmaps.Add(cover);

            var total = Value(media, "comments");
            var model = new CommentCardViewModel
            {
                Platform = MediaCardPlatform.Douyin,
                Cover = cover,
                SourceTitle = string.IsNullOrWhiteSpace(media.Title) ? "抖音作品" : media.Title.Trim(),
                CountText = $"热评 {comments.Count}",
                SourceMeta = long.TryParse(total, out var totalCount) && totalCount > 0
                    ? $"共 {MediaCardViewModel.FormatCount(total)} 条评论" : string.Empty,
                HasGif = comments.Any(item => item.IsGif || item.ReplyPreviews.Any(reply => reply.IsGif)),
                HasMoreComments = string.Equals(media.Attributes.GetValueOrDefault("comment_has_more"), bool.TrueString, StringComparison.OrdinalIgnoreCase),
                PageNumber = int.TryParse(media.Attributes.GetValueOrDefault("comment_page"), out var commentPage) && commentPage > 0 ? commentPage : 1,
                Comments = comments,
            };
            return await context.HostServices.RenderCardUriAsync<CommentCard>(model, media.ProviderId, media.MediaId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
        }
    }

    private async Task<Bitmap?> LoadOptionalImageAsync(string? url, ParsedMedia media, string name, CancellationToken cancellationToken, double avatarSize = 0, ConcurrentDictionary<string, bool>? animatedByName = null)
    {
        try
        {
            return await LoadImageAsync(url, media, name, cancellationToken, avatarSize, animatedByName).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音卡片图片加载失败: media_id={media.MediaId}, name={name}, error={ex.GetType().Name}");
            return null;
        }
    }

    private async Task<Bitmap?> LoadImageAsync(string? url, ParsedMedia media, string name, CancellationToken cancellationToken, double avatarSize = 0, ConcurrentDictionary<string, bool>? animatedByName = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var image = await context.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
            media.ProviderName, url, media.SourceUrl, $"douyin_{media.MediaId}_{name}", PersistLocalFile: true), cancellationToken).ConfigureAwait(false);
        if (avatarSize > 0)
            return !string.IsNullOrWhiteSpace(image.LocalPath)
                ? AvatarBitmapResizer.DecodeFile(image.LocalPath, avatarSize)
                : AvatarBitmapResizer.DecodeBase64(image.Uri, avatarSize);
        if (animatedByName is not null)
            animatedByName[name] = MediaBitmapDecoder.IsAnimatedImage(image.LocalPath, image.Uri);
        return !string.IsNullOrWhiteSpace(image.LocalPath)
            ? context.HostServices.DecodeImageFileForRender(image.LocalPath)
            : context.HostServices.DecodeBase64ImageForRender(image.Uri);
    }

    public async Task<IReadOnlyList<string>> RenderArticleAsync(ParsedMedia media, int? maxPages, CancellationToken cancellationToken)
    {
        var bitmaps = new ConcurrentBag<Bitmap>();
        var imageNumbers = ArticleContent.NumberImages(media.Content);
        using var slots = new SemaphoreSlim(4);
        async Task<Bitmap?> LoadArticleImageAsync(string? url, string label, double avatarSize = 0, int? bodyIndex = null)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var bitmap = bodyIndex is { } index
                    ? await ArticleImageRendering.LoadBodyImageAsync(context.HostServices, media, index, cancellationToken).ConfigureAwait(false)
                    : await LoadImageAsync(url, media, label, cancellationToken, avatarSize).ConfigureAwait(false);
                if (bitmap is not null) bitmaps.Add(bitmap);
                return bitmap;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch
            {
                return null;
            }
            finally { slots.Release(); }
        }

        try
        {
            var coverTask = LoadArticleImageAsync(media.CoverUrl, "article_cover");
            var avatarTask = LoadArticleImageAsync(Value(media, "author_avatar_url"), "article_avatar", 72);
            var blocksTask = Task.WhenAll(media.Content.Select(async (block, index) =>
                {
                    switch (block.Kind)
                    {
                        case MediaContentKind.Image:
                            var bitmap = await LoadArticleImageAsync(block.Url, $"article_{index}", bodyIndex: index).ConfigureAwait(false);
                            var number = imageNumbers.GetValueOrDefault(index);
                            return bitmap is null ? HeyboxArticleBlockViewModel.Paragraph(ArticleContent.UnavailableImageText(block, number))
                                : HeyboxArticleBlockViewModel.Picture(bitmap, block.Caption, number);
                        case MediaContentKind.Video:
                            return string.IsNullOrWhiteSpace(block.Url) ? null : HeyboxArticleBlockViewModel.Video(block.Url);
                        case MediaContentKind.Heading:
                            return string.IsNullOrWhiteSpace(block.Text) ? null : HeyboxArticleBlockViewModel.Heading(block.Text.Trim(), block.Level);
                        case MediaContentKind.Quote:
                            return string.IsNullOrWhiteSpace(block.Text) ? null : HeyboxArticleBlockViewModel.Quote(block.Text.Trim());
                        default:
                            return string.IsNullOrWhiteSpace(block.Text) ? null : HeyboxArticleBlockViewModel.Paragraph(block.Text.Trim());
                    }
                }));

            await Task.WhenAll(coverTask, avatarTask, blocksTask).ConfigureAwait(false);
            var metaText = long.TryParse(Value(media, "create_time"), out var timestamp) && timestamp > 0
                ? DateTimeOffset.FromUnixTimeSeconds(timestamp).ToOffset(TimeSpan.FromHours(8))
                    .ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " 发布"
                : "抖音文章";
            var model = new HeyboxArticleDocumentViewModel
            {
                BrandName = "抖音",
                FooterText = "抖音 · douyin",
                BrandIcon = MediaCardIcons.DouyinNote,
                Cover = await coverTask.ConfigureAwait(false),
                Avatar = await avatarTask.ConfigureAwait(false),
                KindText = "文章",
                Title = string.IsNullOrWhiteSpace(media.Title) ? "抖音文章" : media.Title.Trim(),
                AuthorName = string.IsNullOrWhiteSpace(media.AuthorName) ? "未知用户" : media.AuthorName.Trim(),
                MetaText = metaText,
                Topics = media.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag))
                    .Select(tag => "#" + tag.Trim().TrimStart('#')).Distinct().ToArray(),
                Stats = HeyboxCardViewModel.CreateStats(
                    string.Empty,
                    Value(media, "likes"),
                    Value(media, "collects"),
                    Value(media, "comments")),
                Blocks = (await blocksTask.ConfigureAwait(false)).OfType<HeyboxArticleBlockViewModel>().ToArray(),
            };
            return await ArticlePages<DouyinArticleDocument>.RenderAsync(
                context.HostServices, model, media, maxPages, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
        }
    }

    private static string Value(ParsedMedia media, string key) => media.Attributes.GetValueOrDefault(key, string.Empty);
}
