using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.CardRendering;

/// <summary>
/// 把 provider 产出的评论 <see cref="MediaContentBlock"/>（category=comment）转换为评论卡片条目。
/// 约定的属性：avatar_url、image_url、created（unix 秒）、ip、likes、replies、is_author、reply_preview（见 <see cref="CommentReplies"/>）。
/// </summary>
public static class CommentCardLoader
{
    public const double AvatarDecodeSize = 30;

    /// <param name="loadImage">(url, cacheName, avatarSize, token)，avatarSize 为 0 时按原图解码；失败应返回 null。</param>
    /// <param name="bitmaps">收集已解码的位图，调用方在渲染后统一释放。</param>
    public static async Task<IReadOnlyList<CommentCardItem>> LoadItemsAsync(
        IReadOnlyList<MediaContentBlock> blocks,
        ConcurrentBag<Bitmap> bitmaps,
        Func<string?, string, double, CancellationToken, Task<Bitmap?>> loadImage,
        CancellationToken cancellationToken,
        DateTimeOffset? now = null)
    {
        var imageNumbers = CommentImageNumbering.Number(blocks);
        using var slots = new SemaphoreSlim(4);
        var tasks = blocks.Select(async (block, index) =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var avatarTask = loadImage(block.Attributes.GetValueOrDefault("avatar_url"), $"comment_{index + 1}_avatar", AvatarDecodeSize, cancellationToken);
                var imageTask = loadImage(block.Attributes.GetValueOrDefault("image_url"), $"comment_{index + 1}_image", 0, cancellationToken);
                var replies = CommentReplies.Decode(block);
                var replyImageTasks = replies.Select((reply, replyIndex) =>
                    !string.IsNullOrWhiteSpace(reply.ImageUrl)
                        ? loadImage(reply.ImageUrl, $"comment_{index + 1}_reply_{replyIndex + 1}_image", 0, cancellationToken)
                        : Task.FromResult<Bitmap?>(null)).ToArray();
                try
                {
                    await Task.WhenAll(new Task[] { avatarTask, imageTask }.Concat(replyImageTasks)).ConfigureAwait(false);
                }
                finally
                {
                    if (avatarTask.IsCompletedSuccessfully && avatarTask.Result is { } avatarBitmap) bitmaps.Add(avatarBitmap);
                    if (imageTask.IsCompletedSuccessfully && imageTask.Result is { } imageBitmap) bitmaps.Add(imageBitmap);
                    foreach (var task in replyImageTasks)
                        if (task.IsCompletedSuccessfully && task.Result is { } replyBitmap) bitmaps.Add(replyBitmap);
                }

                var replyImages = replyImageTasks.Select(task => task.Result).ToArray();
                return CreateItem(block, index, await avatarTask.ConfigureAwait(false), await imageTask.ConfigureAwait(false), now, replyImages, imageNumbers);
            }
            finally { slots.Release(); }
        }).ToArray();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <param name="imageNumbers">整张卡片的取图编号（<see cref="CommentImageNumbering.Number"/>），为 null 时不标编号。</param>
    public static CommentCardItem CreateItem(MediaContentBlock block, int index, Bitmap? avatar, Bitmap? image, DateTimeOffset? now = null,
        IReadOnlyList<Bitmap?>? replyImages = null, IReadOnlyList<CommentImageSlot>? imageNumbers = null)
    {
        int NumberOf(int? replyIndex) =>
            imageNumbers?.FirstOrDefault(slot => slot.CommentIndex == index && slot.ReplyIndex == replyIndex)?.Number ?? 0;
        var timeText = long.TryParse(block.Attributes.GetValueOrDefault("created"), out var timestamp) && timestamp > 0
            ? CommentCardViewModel.FormatRelativeTime(DateTimeOffset.FromUnixTimeSeconds(timestamp).ToOffset(TimeSpan.FromHours(8)), now)
            : string.Empty;
        var location = CommentCardViewModel.NormalizeLocation(block.Attributes.GetValueOrDefault("ip"));
        var replies = long.TryParse(block.Attributes.GetValueOrDefault("replies"), out var count) ? count : 0;
        var likes = block.Attributes.GetValueOrDefault("likes", "0");
        var message = block.Text.Trim();
        if (image is not null && message is ("[表情]" or "[图片]"))
            message = string.Empty;
        return new CommentCardItem
        {
            Floor = index + 1,
            ImageNumber = NumberOf(null),
            Avatar = avatar,
            Image = image,
            IsGif = !string.IsNullOrWhiteSpace(block.Attributes.GetValueOrDefault("gif_url"))
                    || !string.IsNullOrWhiteSpace(block.Attributes.GetValueOrDefault("gif_urls"))
                    || (block.Attributes.GetValueOrDefault("image_url") is { Length: > 0 } imgUrl
                        && imgUrl.Contains(".gif", StringComparison.OrdinalIgnoreCase)),
            UserName = string.IsNullOrWhiteSpace(block.Caption) ? "未知用户" : block.Caption.Trim(),
            IsAuthor = string.Equals(block.Attributes.GetValueOrDefault("is_author"), bool.TrueString, StringComparison.OrdinalIgnoreCase),
            Meta = string.Join(" · ", new[] { timeText, location }.Where(value => !string.IsNullOrWhiteSpace(value))),
            Message = message,
            LikeText = long.TryParse(likes, out var likeCount) && likeCount > 0 ? MediaCardViewModel.FormatCount(likes) : "0",
            ReplyText = replies > 0 ? $"{MediaCardViewModel.FormatCount(replies.ToString())} 条回复" : string.Empty,
            ShowDivider = index > 0,
            ReplyPreviews = CommentReplies.Decode(block)
                .Select((reply, replyIndex) => (reply, replyIndex, replyImage: replyImages is not null && replyIndex < replyImages.Count ? replyImages[replyIndex] : null))
                .Where(entry => !string.IsNullOrWhiteSpace(entry.reply.Text) || entry.replyImage is not null)
                .Select(entry =>
                {
                    var replyText = entry.reply.Text.Trim();
                    if (entry.replyImage is not null && replyText is ("[表情]" or "[图片]"))
                        replyText = string.Empty;
                    return new CommentReplyLine
                    {
                        UserName = string.IsNullOrWhiteSpace(entry.reply.UserName) ? "未知用户" : entry.reply.UserName.Trim(),
                        Text = replyText,
                        IsAuthor = entry.reply.IsAuthor,
                        Image = entry.replyImage,
                        IsGif = entry.reply.ImageUrl is { Length: > 0 } rUrl && rUrl.Contains(".gif", StringComparison.OrdinalIgnoreCase),
                        ImageNumber = NumberOf(entry.replyIndex),
                    };
                })
                .ToArray(),
        };
    }
}
