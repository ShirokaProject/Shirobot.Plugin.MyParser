using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shirobot.Plugin.MyParser.Parsing;

/// <summary>评论下的一条楼中楼回复预览（只保留卡片上要画的字段）。</summary>
public sealed record CommentReplyPreview
{
    [JsonPropertyName("user")] public string UserName { get; init; } = "未知用户";
    [JsonPropertyName("text")] public string Text { get; init; } = string.Empty;
    [JsonPropertyName("is_author")] public bool IsAuthor { get; init; }
    [JsonPropertyName("image_url")] public string? ImageUrl { get; init; }
}

/// <summary>评论区共用工具：楼中楼回复在 <see cref="MediaContentBlock.Attributes"/> 中的编码，以及评论挑选规则。</summary>
public static class CommentReplies
{
    /// <summary>评论 block 上存放回复预览 JSON 数组的属性名。</summary>
    public const string AttributeName = "reply_preview";

    public static string Encode(IReadOnlyList<CommentReplyPreview> replies) =>
        replies.Count == 0 ? string.Empty : JsonSerializer.Serialize(replies);

    public static IReadOnlyList<CommentReplyPreview> Decode(MediaContentBlock block)
    {
        var json = block.Attributes.GetValueOrDefault(AttributeName);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<CommentReplyPreview>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>
    /// 开启"优先带图"时要多拉的候选数量：至少 30 条或 3 倍，最多 60 条。
    /// </summary>
    public static int CandidateCount(int maxCount, bool preferWithImages) =>
        preferWithImages ? Math.Min(60, Math.Max(maxCount, Math.Max(30, maxCount * 3))) : maxCount;

    /// <summary>
    /// 从按热度排好的候选里取 <paramref name="maxCount"/> 条：带图的先入选，剩余名额按原顺序补齐；
    /// 最终仍保持原来的热度顺序（置顶评论依旧在最前）。
    /// </summary>
    public static List<T> SelectPreferringImages<T>(IReadOnlyList<T> candidates, int maxCount, Func<T, bool> hasImage)
    {
        if (candidates.Count <= maxCount) return candidates.ToList();
        var chosen = new HashSet<int>();
        for (var i = 0; i < candidates.Count && chosen.Count < maxCount; i++)
            if (hasImage(candidates[i])) chosen.Add(i);
        for (var i = 0; i < candidates.Count && chosen.Count < maxCount; i++)
            chosen.Add(i);
        return candidates.Where((_, index) => chosen.Contains(index)).ToList();
    }
}

/// <summary>评论卡片上一张可取的图：<see cref="ReplyIndex"/> 为 null 表示评论本身的图，否则是第几条楼中楼回复（从 0 开始）。</summary>
public sealed record CommentImageSlot(int Number, int CommentIndex, int? ReplyIndex);

/// <summary>
/// 评论卡片的取图编号：按评论顺序，先评论本身的图、再它的楼中楼回复图，依次编为 1、2、3……
/// 卡片渲染和回复取图都按这里的规则编号，保证两边一致；编号只看数据里有没有图片地址，不受图片下载成败影响。
/// </summary>
public static class CommentImageNumbering
{
    public static IReadOnlyList<CommentImageSlot> Number(IReadOnlyList<MediaContentBlock> comments)
    {
        var slots = new List<CommentImageSlot>();
        for (var commentIndex = 0; commentIndex < comments.Count; commentIndex++)
        {
            var block = comments[commentIndex];
            if (HasOwnImage(block))
                slots.Add(new CommentImageSlot(slots.Count + 1, commentIndex, null));
            var replies = CommentReplies.Decode(block);
            for (var replyIndex = 0; replyIndex < replies.Count; replyIndex++)
                if (!string.IsNullOrWhiteSpace(replies[replyIndex].ImageUrl))
                    slots.Add(new CommentImageSlot(slots.Count + 1, commentIndex, replyIndex));
        }
        return slots;
    }

    public static bool HasOwnImage(MediaContentBlock block)
    {
        if (!string.IsNullOrWhiteSpace(block.Attributes.GetValueOrDefault("image_url"))) return true;
        var json = block.Attributes.GetValueOrDefault("image_urls");
        if (string.IsNullOrWhiteSpace(json)) return false;
        try { return JsonSerializer.Deserialize<List<string>>(json)?.Any(url => !string.IsNullOrWhiteSpace(url)) == true; }
        catch (JsonException) { return false; }
    }
}
