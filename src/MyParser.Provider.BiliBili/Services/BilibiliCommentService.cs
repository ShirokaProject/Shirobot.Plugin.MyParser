using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using MyParser.Provider.BiliBili.Infrastructure;
using MyParser.Provider.BiliBili.Models;
using MyParser.Provider.BiliBili.Parsing;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.BiliBili.Services;

/// <summary>
/// 按热度拉取视频评论（x/v2/reply/wbi/main, mode=3），最多翻 3 页。
/// 每条评论自带的楼中楼预览（replies，最多 3 条）直接取用，不额外请求。
/// </summary>
internal sealed class BilibiliCommentService(
    HttpClient http,
    Func<CancellationToken, Task<string>> getMixinKey)
{
    private const int MaxPages = 3;

    public async Task<BilibiliCommentPage> FetchAsync(
        long aid,
        string? authorId,
        string referer,
        int maxCount,
        CancellationToken cancellationToken,
        int replyPreviewCount = 0,
        bool preferWithImages = false,
        string? nextOffset = null)
    {
        if (maxCount <= 0) return new([], [], null);
        var candidateCount = CommentReplies.CandidateCount(maxCount, preferWithImages);
        var comments = new List<BilibiliCommentInfo>(candidateCount);
        var commentIds = new HashSet<string>(StringComparer.Ordinal);
        var offsets = new HashSet<string>(StringComparer.Ordinal);
        if (nextOffset is not null) offsets.Add(nextOffset);

        for (var page = 0; comments.Count < candidateCount && page < MaxPages; page++)
        {
            using var json = await FetchPageAsync(aid, referer, nextOffset, cancellationToken).ConfigureAwait(false);
            var data = json.RootElement.GetPropertyOrDefault("data")
                       ?? throw new BilibiliParseException("B站评论接口未返回 data。");

            // 置顶评论（UP 主置顶）排在最前
            var topReplies = data.GetPropertyOrDefault("top_replies").EnumerateArrayOrEmpty();
            var replies = nextOffset is null ? topReplies.Concat(data.GetPropertyOrDefault("replies").EnumerateArrayOrEmpty())
                : data.GetPropertyOrDefault("replies").EnumerateArrayOrEmpty();
            foreach (var item in replies)
            {
                var comment = ParseComment(item, authorId, replyPreviewCount);
                if (comment is null || !commentIds.Add(comment.CommentId)) continue;
                comments.Add(comment);
            }

            var cursor = data.GetPropertyOrDefault("cursor");
            var newOffset = cursor?.GetPropertyOrDefault("pagination_reply")?.GetStringOrDefault("next_offset");
            if (cursor?.GetBoolOrDefault("is_end") == true
                || string.IsNullOrWhiteSpace(newOffset)
                || !offsets.Add(newOffset))
            {
                nextOffset = null;
                break;
            }

            nextOffset = newOffset;
            if (comments.Count < candidateCount && page + 1 < MaxPages)
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        var selected = preferWithImages
            ? CommentReplies.SelectPreferringImages(comments, maxCount, comment => !string.IsNullOrWhiteSpace(comment.ImageUrl))
            : comments.Take(maxCount).ToList();
        // Keep the rest of the fetched API pages behind this card.
        var selectedIds = selected.Select(comment => comment.CommentId).ToHashSet(StringComparer.Ordinal);
        return new(selected, comments.Where(comment => !selectedIds.Contains(comment.CommentId)).ToArray(), nextOffset);
    }

    private async Task<JsonDocument> FetchPageAsync(long aid, string referer, string? nextOffset, CancellationToken cancellationToken)
    {
        // Preserve the cursor's JSON representation before WBI encoding.
        var offset = JsonEncodedText.Encode(nextOffset ?? string.Empty, JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
        var parameters = new Dictionary<string, object?>
        {
            ["oid"] = aid,
            ["type"] = 1,
            ["mode"] = 3,
            ["pagination_str"] = $"{{\"offset\":\"{offset}\"}}",
            ["plat"] = 1,
            ["web_location"] = 1315875,
        };
        if (string.IsNullOrWhiteSpace(nextOffset)) parameters["seek_rpid"] = string.Empty;

        var signed = BilibiliWbiSigner.Sign(parameters, await getMixinKey(cancellationToken).ConfigureAwait(false));
        var query = BilibiliWbiSigner.EncodeQuery(signed);
        using var request = new HttpRequestMessage(HttpMethod.Get, BilibiliConstants.CommentMainApi + "?" + query);
        request.Headers.TryAddWithoutValidation("User-Agent", BilibiliConstants.UserAgent);
        request.Headers.TryAddWithoutValidation("Referer", referer);
        request.Headers.TryAddWithoutValidation("Origin", BilibiliConstants.Origin);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        if (!string.IsNullOrWhiteSpace(MyParserRuntime.BilibiliCookie))
            request.Headers.TryAddWithoutValidation("Cookie", MyParserRuntime.BilibiliCookie);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken).ConfigureAwait(false)
                   ?? throw new BilibiliParseException("B站评论接口返回空响应。");
        var code = json.RootElement.GetInt32OrDefault("code");
        if (code == 0) return json;

        var message = json.RootElement.GetStringOrDefault("message") ?? "未知错误";
        json.Dispose();
        throw new BilibiliParseException($"B站评论接口错误 {code}: {message}");
    }

    internal static BilibiliCommentInfo? ParseComment(JsonElement item, string? authorId, int replyPreviewCount = 0)
    {
        var content = item.GetPropertyOrDefault("content");
        var message = content?.GetStringOrDefault("message")?.Trim();
        if (string.IsNullOrWhiteSpace(message)) return null;

        var commentId = item.GetStringOrDefault("rpid_str") ?? item.GetInt64OrDefault("rpid").ToString();
        if (string.IsNullOrWhiteSpace(commentId) || commentId == "0") return null;

        var member = item.GetPropertyOrDefault("member");
        var memberId = member?.GetPropertyOrDefault("mid") is { ValueKind: JsonValueKind.String } mid
            ? mid.GetString()
            : member?.GetInt64OrDefault("mid").ToString();
        var firstPicture = content?.GetPropertyOrDefault("pictures").EnumerateArrayOrEmpty().FirstOrDefault();
        var replyControl = item.GetPropertyOrDefault("reply_control");
        return new BilibiliCommentInfo
        {
            CommentId = commentId,
            Message = message,
            UserName = member?.GetStringOrDefault("uname") ?? "未知用户",
            UserId = string.IsNullOrWhiteSpace(memberId) || memberId == "0" ? null : memberId,
            UserAvatarUrl = member?.GetStringOrDefault("avatar"),
            ImageUrl = firstPicture is { ValueKind: JsonValueKind.Object } picture ? picture.GetStringOrDefault("img_src") : null,
            IpLocation = replyControl?.GetStringOrDefault("location"),
            LikeCount = item.GetInt64OrDefault("like"),
            ReplyCount = item.GetInt64OrDefault("rcount"),
            CreateTimeUnixSeconds = item.GetInt64OrDefault("ctime"),
            IsAuthor = !string.IsNullOrWhiteSpace(authorId) && string.Equals(memberId, authorId, StringComparison.Ordinal),
            ReplyPreviews = replyPreviewCount <= 0 ? [] : item.GetPropertyOrDefault("replies").EnumerateArrayOrEmpty()
                .Select(reply => ParseComment(reply, authorId))
                .OfType<BilibiliCommentInfo>()
                .Take(replyPreviewCount)
                .Select(reply => new CommentReplyPreview { UserName = reply.UserName, Text = StripReplyPrefix(reply.Message), IsAuthor = reply.IsAuthor })
                .ToArray(),
        };
    }

    /// <summary>楼中楼里 "回复 @某人 :" 前缀在卡片上没有意义，去掉。</summary>
    private static string StripReplyPrefix(string message)
    {
        if (!message.StartsWith("回复 @", StringComparison.Ordinal)) return message;
        var colon = message.IndexOfAny([':', '：']);
        return colon > 0 && colon + 1 < message.Length ? message[(colon + 1)..].TrimStart() : message;
    }
}
