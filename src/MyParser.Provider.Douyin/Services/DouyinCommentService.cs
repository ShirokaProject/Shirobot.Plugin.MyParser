using System.Text.Json;
using MyParser.Provider.Douyin.Infrastructure;
using MyParser.Provider.Douyin.Models;
using ShiroBot.SDK.Abstractions;
using Shirobot.Plugin.MyParser.Parsing;
using static MyParser.Provider.Douyin.Infrastructure.DouyinRequestHeaders;
using static MyParser.Provider.Douyin.Parsing.DouyinParseHelpers;
using static MyParser.Provider.Douyin.Parsing.DouyinQueryBuilder;

namespace MyParser.Provider.Douyin.Services;

internal sealed record DouyinCommentFetchResult(
    List<DouyinCommentInfo> Comments,
    List<DouyinCommentInfo> OverflowComments,
    long NextCursor,
    bool HasMore);

internal sealed class DouyinCommentService(
    HttpClient http,
    DouyinGuestSession guestSession,
    DouyinMsTokenProvider msTokenProvider)
{
    public async Task<List<DouyinCommentInfo>> FetchAsync(
        DouyinParseResult result,
        int maxCount,
        CancellationToken cancellationToken,
        int replyPreviewCount = 0,
        bool preferWithImages = false,
        long startCursor = 0)
    {
        var fetched = await FetchWithCursorAsync(result, maxCount, cancellationToken, replyPreviewCount, preferWithImages, startCursor);
        return fetched.Comments;
    }

    public async Task<DouyinCommentFetchResult> FetchWithCursorAsync(
        DouyinParseResult result,
        int maxCount,
        CancellationToken cancellationToken,
        int replyPreviewCount = 0,
        bool preferWithImages = false,
        long startCursor = 0)
    {
        // 优先带图时多拉候选，挑完再截到 maxCount。
        var candidateCount = CommentReplies.CandidateCount(maxCount, preferWithImages);
        var referer = result.SourceUrl
            ?? (result.IsGallery
                ? $"https://www.douyin.com/note/{result.AwemeId}"
                : $"https://www.douyin.com/video/{result.AwemeId}");
        var ttwid = guestSession.Get("ttwid") ?? GetConfiguredCookie("ttwid");
        var msToken = GetConfiguredCookie("msToken")
                      ?? await msTokenProvider.GetAsync(ttwid, cancellationToken);
        guestSession.Set("msToken", msToken);
        var webId = guestSession.Get("user_unique_id")
                    ?? guestSession.Get("webid")
                    ?? GenerateNumericWebId();
        var verifyFp = GetConfiguredCookie("s_v_web_id")
                       ?? GetConfiguredCookie("verifyFp")
                       ?? GetConfiguredCookie("fp")
                       ?? guestSession.Get("s_v_web_id")
                       ?? guestSession.Get("verifyFp");
        var comments = new List<DouyinCommentInfo>(candidateCount);
        var commentIds = new HashSet<string>(StringComparer.Ordinal);
        long cursor = Math.Max(0, startCursor);
        var hasMore = false;
        var pageCount = 0;
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音评论接口请求开始: aweme_id={result.AwemeId}, start_cursor={cursor}, max_count={maxCount}, ms_token_present={!string.IsNullOrWhiteSpace(msToken)}, web_id={webId}");

        while (comments.Count < candidateCount && pageCount++ < 10)
        {
            using var doc = await FetchPageAsync(
                result.AwemeId,
                cursor,
                Math.Min(20, candidateCount - comments.Count),
                msToken,
                webId,
                verifyFp,
                referer,
                cancellationToken);
            var root = doc.RootElement;
            TryGetProperty(root, "comments", out var items);
            var responseCount = items.ValueKind == JsonValueKind.Array ? items.GetArrayLength() : 0;
            var apiHasMore = GetBool(root, "has_more");
            var nextCursor = GetLong(root, "cursor");
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音评论接口分页返回: aweme_id={result.AwemeId}, page={pageCount}, cursor={cursor}, response_count={responseCount}, has_more={apiHasMore}, next_cursor={nextCursor}");

            foreach (var item in items.EnumerateArray())
            {
                var comment = ParseComment(item, result.AuthorId, replyPreviewCount);
                if (comment is not null
                    && (string.IsNullOrWhiteSpace(comment.CommentId) || commentIds.Add(comment.CommentId)))
                {
                    global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音评论模型解析: aweme_id={result.AwemeId}, comment_id={comment.CommentId}, user={comment.UserName}, images={comment.ImageUrls.Count}, gif={!string.IsNullOrWhiteSpace(comment.GifUrl)}, likes={comment.LikeCount}, replies={comment.ReplyCount}, create_time={comment.CreateTimeUnixSeconds}");
                    comments.Add(comment);
                    if (comments.Count >= candidateCount)
                    {
                        break;
                    }
                }
            }

            hasMore = apiHasMore && nextCursor > cursor;
            if (!hasMore)
            {
                cursor = nextCursor > cursor ? nextCursor : cursor;
                break;
            }

            cursor = nextCursor;
            if (comments.Count >= candidateCount)
            {
                break;
            }

            await Task.Delay(350, cancellationToken);
        }

        var selected = preferWithImages
            ? CommentReplies.SelectPreferringImages(comments, maxCount, comment => comment.ImageUrls.Count > 0)
            : comments.Take(maxCount).ToList();
        if (replyPreviewCount > 0)
        {
            await PopulateReplyPreviewsAsync(
                selected,
                result.AwemeId,
                result.AuthorId,
                replyPreviewCount,
                msToken,
                webId,
                verifyFp,
                referer,
                cancellationToken);
        }
        var selectedSet = new HashSet<DouyinCommentInfo>(selected);
        var overflow = comments.Where(comment => !selectedSet.Contains(comment)).ToList();
        return new DouyinCommentFetchResult(selected, overflow, cursor, hasMore || overflow.Count > 0);
    }

    private async Task PopulateReplyPreviewsAsync(
        List<DouyinCommentInfo> comments,
        string awemeId,
        string? authorId,
        int replyPreviewCount,
        string? msToken,
        string webId,
        string? verifyFp,
        string referer,
        CancellationToken cancellationToken)
    {
        var targets = new List<int>();
        for (var i = 0; i < comments.Count; i++)
        {
            var comment = comments[i];
            if (comment.ReplyCount > 0 && comment.ReplyPreviews.Count == 0 && !string.IsNullOrWhiteSpace(comment.CommentId))
            {
                targets.Add(i);
            }
        }

        if (targets.Count == 0) return;

        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音楼中楼开始补拉: aweme_id={awemeId}, targets={targets.Count}, preview_count={replyPreviewCount}");
        using var gate = new SemaphoreSlim(2);
        var tasks = targets.Select(async index =>
        {
            var comment = comments[index];
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var doc = await FetchReplyPageAsync(
                    awemeId, comment.CommentId, 0, Math.Max(replyPreviewCount, 10), msToken, webId, verifyFp, referer, cancellationToken);
                var root = doc.RootElement;
                if (!TryGetProperty(root, "comments", out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音楼中楼返回为空: aweme_id={awemeId}, cid={comment.CommentId}");
                    return;
                }

                var rawCount = items.GetArrayLength();
                var previews = items.EnumerateArray()
                    .Select(item => ParseReplyPreview(item, authorId, comment.CommentId))
                    .OfType<CommentReplyPreview>()
                    .Take(replyPreviewCount)
                    .ToArray();
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音楼中楼解析完成: aweme_id={awemeId}, cid={comment.CommentId}, raw={rawCount}, parsed={previews.Length}");
                if (previews.Length > 0)
                {
                    comments[index] = comment with { ReplyPreviews = previews };
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                       && ex is HttpRequestException or IOException or JsonException or DouyinParseException or TaskCanceledException)
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音楼中楼获取失败: aweme_id={awemeId}, cid={comment.CommentId}, error={ex.Message}");
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private Task<JsonDocument> FetchPageAsync(
        string awemeId,
        long cursor,
        int count,
        string? msToken,
        string webId,
        string? verifyFp,
        string referer,
        CancellationToken cancellationToken)
    {
        var query = BuildCommentListQuery(awemeId, cursor, count, msToken, webId, verifyFp);
        return FetchSignedEndpointAsync("aweme/v1/web/comment/list/", query, referer, cancellationToken);
    }

    private Task<JsonDocument> FetchReplyPageAsync(
        string awemeId,
        string commentId,
        long cursor,
        int count,
        string? msToken,
        string webId,
        string? verifyFp,
        string referer,
        CancellationToken cancellationToken)
    {
        var uifid = GetConfiguredCookie("UIFID")
                    ?? GetConfiguredCookie("UIFID_TEMP")
                    ?? guestSession.Get("uifid")
                    ?? guestSession.Get("uifid_temp")
                    ?? guestSession.Get("uifidtemp");
        var query = BuildCommentReplyQuery(awemeId, commentId, cursor, count, msToken, webId, verifyFp, uifid);
        return FetchSignedEndpointAsync("aweme/v1/web/comment/list/reply/", query, referer, cancellationToken);
    }

    private async Task<JsonDocument> FetchSignedEndpointAsync(
        string endpoint,
        string query,
        string referer,
        CancellationToken cancellationToken)
    {
        var aBogus = ABogusSigner.Sign(query, DouyinConstants.UserAgent);
        var path = endpoint + "?" + query + "&a_bogus=" + Uri.EscapeDataString(aBogus);
        try
        {
            return await GetValidatedPageAsync("https://www.douyin.com/" + path, referer, cancellationToken);
        }
        catch (DouyinParseException)
        {
            return await GetValidatedPageAsync("https://www-hj.douyin.com/" + path, referer, cancellationToken);
        }
    }

    private async Task<JsonDocument> GetValidatedPageAsync(
        string url,
        string referer,
        CancellationToken cancellationToken)
    {
        var doc = await GetJsonAsync(url, referer, cancellationToken);
        var root = doc.RootElement;
        if (GetInt(root, "status_code") == 0
            && TryGetProperty(root, "comments", out var comments)
            && comments.ValueKind == JsonValueKind.Array)
        {
            return doc;
        }

        var statusCode = GetInt(root, "status_code");
        doc.Dispose();
        throw new DouyinParseException($"评论接口返回无效业务数据：status_code={statusCode}");
    }

    private async Task<JsonDocument> GetJsonAsync(
        string url,
        string referer,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyDefaultHeaders(request, referer);
        var cookie = BuildRequestCookie();
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var response = await http.SendAsync(request, cancellationToken);
        guestSession.Capture(response);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new DouyinParseException($"评论接口请求失败：HTTP {(int)response.StatusCode}");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new DouyinParseException("评论接口返回空响应，可能需要更新 DouyinCookie。");
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new DouyinParseException("评论接口返回的不是有效 JSON：" + ex.Message);
        }
    }

    private static DouyinCommentInfo? ParseComment(JsonElement item, string? authorId, int replyPreviewCount = 0)
    {
        var text = GetString(item, "text")?.Trim();
        var (imageUrls, gifUrls, hasSticker) = ExtractCommentMedia(item);
        if (string.IsNullOrWhiteSpace(text) && imageUrls.Count == 0)
        {
            return null;
        }

        TryGetProperty(item, "user", out var user);
        var userId = user.ValueKind == JsonValueKind.Object
            ? GetString(user, "uid") ?? GetString(user, "sec_uid")
            : null;
        var userSecId = user.ValueKind == JsonValueKind.Object ? GetString(user, "sec_uid") : null;
        var avatarUrl = user.ValueKind == JsonValueKind.Object
                        && TryGetProperty(user, "avatar_thumb", out var avatar)
            ? EnumerateUrlList(avatar).FirstOrDefault()
            : null;
        return new DouyinCommentInfo
        {
            CommentId = GetString(item, "cid") ?? string.Empty,
            Text = string.IsNullOrWhiteSpace(text) ? (hasSticker ? "[表情]" : "[图片]") : text,
            UserName = user.ValueKind == JsonValueKind.Object
                ? GetString(user, "nickname") ?? "未知用户"
                : "未知用户",
            UserId = userId,
            DisplayUserId = user.ValueKind == JsonValueKind.Object
                ? GetString(user, "unique_id") ?? GetString(user, "short_id") ?? GetString(user, "uid")
                : null,
            UserAvatarUrl = avatarUrl,
            ImageUrls = imageUrls,
            GifUrls = gifUrls,
            IpLabel = GetString(item, "ip_label"),
            LikeCount = GetLong(item, "digg_count"),
            ReplyCount = GetLong(item, "reply_comment_total"),
            CreateTimeUnixSeconds = GetLong(item, "create_time"),
            IsAuthor = !string.IsNullOrWhiteSpace(authorId)
                       && string.Equals(userSecId, authorId, StringComparison.Ordinal),
            // 列表接口在 reply_comment 里附带少量楼中楼预览（常见为作者回复），没有时再由 PopulateReplyPreviewsAsync 补充。
            ReplyPreviews = replyPreviewCount > 0
                            && TryGetProperty(item, "reply_comment", out var replyItems)
                            && replyItems.ValueKind == JsonValueKind.Array
                ? replyItems.EnumerateArray()
                    .Select(reply => ParseReplyPreview(reply, authorId, GetString(item, "cid")))
                    .OfType<CommentReplyPreview>()
                    .Take(replyPreviewCount)
                    .ToArray()
                : [],
        };
    }

    private static CommentReplyPreview? ParseReplyPreview(JsonElement item, string? authorId, string? rootCommentId)
    {
        var parsed = ParseComment(item, authorId);
        if (parsed is null) return null;

        var replyToReplyId = GetString(item, "reply_to_reply_id");
        var isNestedSubReply = !string.IsNullOrWhiteSpace(replyToReplyId)
                               && replyToReplyId != "0"
                               && !string.Equals(replyToReplyId, rootCommentId, StringComparison.Ordinal);
        var replyToUser = GetString(item, "reply_to_username");
        if (string.IsNullOrWhiteSpace(replyToUser)
            && TryGetProperty(item, "reply_to_user_info", out var replyToUserInfo))
        {
            replyToUser = GetString(replyToUserInfo, "nickname");
        }

        var text = isNestedSubReply && !string.IsNullOrWhiteSpace(replyToUser)
            ? $"回复 @{replyToUser.Trim()}：{parsed.Text}"
            : parsed.Text;

        return new CommentReplyPreview
        {
            UserName = parsed.UserName,
            Text = text,
            IsAuthor = parsed.IsAuthor,
            ImageUrl = parsed.ImageUrls.FirstOrDefault(),
        };
    }

    private static (List<string> ImageUrls, List<string> GifUrls, bool HasSticker) ExtractCommentMedia(JsonElement item)
    {
        var urls = new List<string>();
        var gifUrls = new List<string>();
        var hasSticker = false;

        if (TryGetProperty(item, "image_list", out var images) && images.ValueKind == JsonValueKind.Array)
        {
            foreach (var image in images.EnumerateArray())
            {
                var selectedUrl = SelectPreferredMediaUrl(image,
                    "origin_url", "medium_url", "label_large", "download_url", "image_url", "url_default");
                if (selectedUrl is null) continue;
                urls.Add(selectedUrl);
                var format = GetString(image, "format") ?? GetString(image, "image_type");
                if (string.Equals(format, "gif", StringComparison.OrdinalIgnoreCase) || IsGifUrl(selectedUrl))
                {
                    gifUrls.Add(selectedUrl);
                }
            }

            if (images.GetArrayLength() > 0 && urls.Count == 0)
            {
                var shapes = images.EnumerateArray()
                    .Select(image => image.ValueKind == JsonValueKind.Object
                        ? string.Join(',', image.EnumerateObject().Select(property => property.Name))
                        : image.ValueKind.ToString());
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音评论附图字段存在但 URL 未命中: image_count={images.GetArrayLength()}, image_shapes={string.Join('|', shapes)}");
            }
        }

        if (TryGetProperty(item, "sticker", out var sticker) && sticker.ValueKind == JsonValueKind.Object)
        {
            var animateUrl = SelectPreferredMediaUrl(sticker, "animate_url");
            var stickerUrl = animateUrl ?? SelectPreferredMediaUrl(sticker, "static_url", "origin_url", "medium_url", "thumbnail_url", "url_list");
            if (stickerUrl is not null)
            {
                hasSticker = true;
                urls.Add(stickerUrl);
                if (IsGifUrl(stickerUrl))
                {
                    gifUrls.Add(stickerUrl);
                }
            }
        }

        return (urls.Distinct(StringComparer.Ordinal).ToList(), gifUrls.Distinct(StringComparer.Ordinal).ToList(), hasSticker);
    }

    private static string? SelectPreferredMediaUrl(JsonElement container, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (!TryGetProperty(container, propertyName, out var resource)) continue;
            var url = EnumerateCommentImageUrls(resource).FirstOrDefault();
            if (url is not null) return url;
        }

        return EnumerateCommentImageUrls(container).FirstOrDefault();
    }

    private static bool IsGifUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            || uri.Query.Contains("format=gif", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> EnumerateCommentImageUrls(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                yield return uri.ToString();
            }

            yield break;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            foreach (var url in EnumerateCommentImageUrls(item))
                yield return url;
            yield break;
        }

        if (value.ValueKind != JsonValueKind.Object) yield break;
        foreach (var property in value.EnumerateObject())
        {
            if (property.Name.Contains("url", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var url in EnumerateCommentImageUrls(property.Value)) yield return url;
            }
        }
    }

    private static string? GetConfiguredCookie(string name)
    {
        foreach (var part in MyParserRuntime.DouyinCookie.Split(
                     ';',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator > 0 && string.Equals(part[..separator], name, StringComparison.OrdinalIgnoreCase))
            {
                return part[(separator + 1)..];
            }
        }

        return null;
    }

    private string BuildRequestCookie()
    {
        var configured = MyParserRuntime.DouyinCookie.Split(
                ';',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !part.StartsWith("msToken=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var configuredNames = configured
            .Select(part => part.Split('=', 2)[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        configured.AddRange(guestSession.BuildCookieHeader()
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !configuredNames.Contains(part.Split('=', 2)[0])));
        return string.Join("; ", configured);
    }

    private static string GenerateNumericWebId()
        => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString()
           + Random.Shared.Next(100000, 999999);
}
