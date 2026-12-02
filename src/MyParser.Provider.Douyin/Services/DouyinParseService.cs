using MyParser.Provider.Douyin.Infrastructure;
using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Parsing;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ShiroBot.SDK.Abstractions;
using MyParser.Provider.Douyin.Abstractions;
using static MyParser.Provider.Douyin.Parsing.DouyinAwemeExtractor;
using static MyParser.Provider.Douyin.Parsing.DouyinCoverSelector;
using static MyParser.Provider.Douyin.Infrastructure.DouyinRequestHeaders;
using static MyParser.Provider.Douyin.Parsing.DouyinParseHelpers;
using static MyParser.Provider.Douyin.Parsing.DouyinQueryBuilder;
using static MyParser.Provider.Douyin.Parsing.DouyinUrlParser;

namespace MyParser.Provider.Douyin.Services;

public sealed class DouyinParseService(HttpClient http, IReadOnlyList<IDouyinWorkParser> workParsers, PluginConfig config)
{
    private readonly DouyinMsTokenProvider _msTokenProvider = new(http);
    private readonly Lock _cookieLock = new();
    private string _sessionCookie = MyParserRuntime.DouyinCookie;
    private DouyinGuestSession _session = new(MyParserRuntime.DouyinCookie);

    private DouyinGuestSession _guestSession
    {
        get
        {
            lock (_cookieLock)
            {
                var cookie = MyParserRuntime.DouyinCookie;
                if (!string.Equals(_sessionCookie, cookie, StringComparison.Ordinal))
                {
                    _sessionCookie = cookie;
                    _session = new DouyinGuestSession(cookie);
                }
                return _session;
            }
        }
    }
    public async Task<DouyinParseResult> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        var entryStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var inputUrl = ExtractDouyinUrl(text);
        string sourceUrl;
        string? awemeId;
        if (inputUrl is null)
        {
            var shareCommand = DouyinShareCommandExtractor.ExtractShareCommand(text)
                ?? throw new DouyinParseException("未检测到抖音链接或口令。请发送作品链接、已配置的短链或分享口令。");
            var (articleResult, resolvedUrl, resolvedAwemeId) = await ResolveShareCommandAsync(shareCommand, entryStopwatch, cancellationToken).ConfigureAwait(false);
            if (articleResult is not null)
            {
                return articleResult;
            }

            sourceUrl = resolvedUrl ?? throw new DouyinParseException("抖音口令未解析出有效的作品链接。");
            awemeId = resolvedAwemeId;
        }
        else
        {
            sourceUrl = inputUrl;
            if (DouyinUrlMatcher.ExtractMusicId(new Uri(sourceUrl)) is { } musicId)
                return await FetchMusicAsync(musicId, cancellationToken);
            if (IsLiveUrl(sourceUrl))
            {
                return DouyinParseResult.IgnoredLive(sourceUrl);
            }

            awemeId = ExtractAwemeId(sourceUrl);
        }
        if (awemeId is null)
        {
            if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var landingUri)
                || !ShareLinkDomains.IsPlatformHost(SharePlatform.Douyin, landingUri.IdnHost))
                throw new DouyinParseException("自定义抖音链接未跳转到可识别的作品地址。");
            var landingPage = await InspectLandingPageAsync(sourceUrl, cancellationToken);
            sourceUrl = landingPage.FinalUrl;
            if (landingPage.MusicId is { } redirectedMusicId)
                return await FetchMusicAsync(redirectedMusicId, cancellationToken);
            awemeId = landingPage.AwemeId;
        }
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音入口解析完成: endpoint={SafeEndpoint(sourceUrl)}, elapsed_ms={entryStopwatch.ElapsedMilliseconds}");
        if (awemeId is null)
        {
            throw new DouyinParseException("未能从最终页面提取作品 ID。可能不是公开视频/图集链接。");
        }

        JsonDocument detail;
        var phases = new List<string>();
        try
        {
            detail = await FetchSharePageDataAsync(awemeId, sourceUrl, cancellationToken);
            phases.Add("share=ok");
        }
        catch (Exception ex) when (CanTryAlternative(ex, cancellationToken))
        {
            phases.Add("share=" + ex.Message);
            try { await _guestSession.EnsureRegisteredAsync(http, cancellationToken); }
            catch (Exception registrationError) when (CanTryAlternative(registrationError, cancellationToken))
            { phases.Add("guest-register=" + registrationError.Message); }
            try
            {
                detail = await FetchSharePageDataAsync(awemeId, sourceUrl, cancellationToken);
                phases.Add("guest-share=ok");
            }
            catch (Exception guestEx) when (CanTryAlternative(guestEx, cancellationToken))
            {
                phases.Add("guest-share=" + guestEx.Message);
                detail = await FetchAwemeDetailAsync(awemeId, sourceUrl, phases, cancellationToken);
            }
        }
        using (detail)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音入口详情获取完成: aweme_id={awemeId}, phases={string.Join(",", phases)}, elapsed_ms={entryStopwatch.ElapsedMilliseconds}");
            var result = ParseAwemeDetail(detail, awemeId, sourceUrl);
            result = await TryApplyGalleryMediaDetailAsync(result, cancellationToken);
            result = await TryApplyUserProfileAsync(result, cancellationToken);
            result = await TryApplyPublishCoverAsync(result, cancellationToken);
            result = await TryApplySearchCoverAsync(result, cancellationToken);
            return await TryApplyCommentsAsync(result, cancellationToken);
        }
    }

    private static DouyinParseResult MergeGalleryMediaDetail(
        DouyinParseResult original,
        DouyinParseResult enriched,
        string source)
    {
        var images = enriched.Images.Count > 0
            ? enriched.Images.Select(image => image with
            {
                ClipType = image.ClipType ?? original.Images.FirstOrDefault(previous =>
                    ImageIdentity(previous.Url) == ImageIdentity(image.Url))?.ClipType,
                LivePhotoUrl = image.LivePhotoUrl ?? original.Images.FirstOrDefault(previous =>
                    ImageIdentity(previous.Url) == ImageIdentity(image.Url))?.LivePhotoUrl,
            }).ToList()
            : original.Images;
        var livePhotoCount = images.Count(image => !string.IsNullOrWhiteSpace(image.LivePhotoUrl));
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音图文媒体详情补全: aweme_id={original.AwemeId}, source={source}, live_photos={livePhotoCount}, music={!string.IsNullOrWhiteSpace(enriched.MusicUrl)}");
        return original with
        {
            Images = images,
            MusicUrl = enriched.MusicUrl ?? original.MusicUrl,
            MusicTitle = enriched.MusicTitle ?? original.MusicTitle,
            MusicAuthor = enriched.MusicAuthor ?? original.MusicAuthor,
            DurationMilliseconds = enriched.DurationMilliseconds > 0
                ? enriched.DurationMilliseconds
                : original.DurationMilliseconds,
        };
    }

    private static string ImageIdentity(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        ? uri.AbsolutePath.Split('~', 2)[0] : url;

    private async Task<DouyinParseResult> TryApplyGalleryMediaDetailAsync(DouyinParseResult result, CancellationToken cancellationToken)
    {
        if (!result.IsGallery || string.IsNullOrWhiteSpace(MyParserRuntime.DouyinCookie)
            || result.Images.All(image => !string.IsNullOrWhiteSpace(image.LivePhotoUrl))) return result;
        try
        {
            using var detail = await FetchAwemeDetailAsync(result.AwemeId,
                result.SourceUrl ?? $"https://www.douyin.com/note/{result.AwemeId}", [], cancellationToken);
            var enriched = ParseAwemeDetail(detail, result.AwemeId, result.SourceUrl!);
            return enriched.IsGallery ? MergeGalleryMediaDetail(result, enriched, "detail") : result;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   ex is DouyinParseException or HttpRequestException or IOException or TaskCanceledException or JsonException)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音图文动态详情补全失败，保留已有图片: aweme_id={result.AwemeId}, error={ex.GetType().Name}");
            return result;
        }
    }

    private async Task<DouyinParseResult> TryApplyCommentsAsync(
        DouyinParseResult result,
        CancellationToken cancellationToken)
    {
        var requestedCount = Math.Clamp(config.DouyinCommentCount, 0, 50);
        var hasCookie = !string.IsNullOrWhiteSpace(MyParserRuntime.DouyinCookie);
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音评论解析检查: aweme_id={result.AwemeId}, enabled={config.DouyinFetchComments}, requested={requestedCount}, cookie_present={hasCookie}");
        if (!config.DouyinFetchComments)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音评论解析跳过: aweme_id={result.AwemeId}, reason=disabled");
            return result;
        }

        if (requestedCount == 0)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音评论解析跳过: aweme_id={result.AwemeId}, reason=count_zero");
            return result;
        }

        if (!hasCookie)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音评论解析跳过: aweme_id={result.AwemeId}, reason=missing_cookie");
            return result;
        }

        try
        {
            var commentService = new DouyinCommentService(http, _guestSession, _msTokenProvider);
            var fetched = await commentService.FetchWithCursorAsync(result, requestedCount, cancellationToken,
                Math.Clamp(config.CommentReplyPreviewCount, 0, 3), config.PreferCommentsWithImages);
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音评论解析完成: aweme_id={result.AwemeId}, requested={requestedCount}, parsed={fetched.Comments.Count}, has_more={fetched.HasMore}, next_cursor={fetched.NextCursor}, with_images={fetched.Comments.Count(comment => comment.ImageUrls.Count > 0)}, with_gifs={fetched.Comments.Count(comment => !string.IsNullOrWhiteSpace(comment.GifUrl))}");
            var pageComments = fetched.Comments.Take(30).ToList();
            var overflow = fetched.Comments.Skip(30).Concat(fetched.OverflowComments).ToList();
            return result with
            {
                Comments = pageComments,
                OverflowComments = overflow,
                CommentNextCursor = fetched.NextCursor,
                CommentHasMore = fetched.HasMore || overflow.Count > 0,
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                   && ex is HttpRequestException or IOException or JsonException or DouyinParseException or TaskCanceledException)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音评论获取失败，继续发送作品: aweme_id={result.AwemeId}, error={ex.Message}");
            return result;
        }
    }

    internal async Task<DouyinCommentFetchResult> FetchCommentsPageAsync(
        string awemeId,
        string? authorId,
        string? sourceUrl,
        bool isGallery,
        long cursor,
        int count,
        CancellationToken cancellationToken)
    {
        var stub = new DouyinParseResult
        {
            AwemeId = awemeId,
            AuthorId = authorId,
            SourceUrl = sourceUrl,
            Images = isGallery ? [new DouyinImageInfo { Url = string.Empty }] : [],
        };
        var commentService = new DouyinCommentService(http, _guestSession, _msTokenProvider);
        return await commentService.FetchWithCursorAsync(
            stub,
            Math.Clamp(count, 1, 30),
            cancellationToken,
            Math.Clamp(config.CommentReplyPreviewCount, 0, 3),
            preferWithImages: false,
            startCursor: cursor);
    }

    private static bool IsLiveUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Host, "live.douyin.com", StringComparison.OrdinalIgnoreCase)
               || string.Equals(uri.Host, "webcast.amemv.com", StringComparison.OrdinalIgnoreCase)
               || uri.AbsolutePath.Contains("/webcast/", StringComparison.OrdinalIgnoreCase)
               || uri.AbsolutePath.Contains("/douyin/webcast/", StringComparison.OrdinalIgnoreCase)
               || uri.Query.Contains("enter_from=live", StringComparison.OrdinalIgnoreCase)
               || uri.Query.Contains("share_previous_page=live", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(string FinalUrl, string? AwemeId, string? MusicId)> InspectLandingPageAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyDefaultHeaders(request, DouyinConstants.HomeUrl);
        AddGuestCookies(request);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        _guestSession.Capture(response);
        var finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
        if (DouyinUrlMatcher.ExtractMusicId(new Uri(finalUrl)) is { } musicId)
            return (finalUrl, null, musicId);
        var awemeId = ExtractAwemeId(finalUrl);
        if (awemeId is not null)
        {
            return (finalUrl, awemeId, null);
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        _guestSession.CaptureHtml(html);
        awemeId = ExtractAwemeId(html);
        return awemeId is null
            ? (finalUrl, null, null)
            : ($"https://www.douyin.com/video/{awemeId}", awemeId, null);
    }

    private async Task<DouyinParseResult> FetchMusicAsync(string musicId, CancellationToken cancellationToken)
    {
        var referer = $"https://www.douyin.com/music/{musicId}";
        try
        {
            // The mobile endpoint works without a configured web Cookie.
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api5-normal-c-hl.amemv.com/aweme/v1/music/detail/?music_id={musicId}&aid=1128");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", DouyinConstants.UserAgent);
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var detail = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            return DouyinMusicService.ParseDetail(detail.RootElement, musicId);
        }
        catch (Exception mobileError) when (!cancellationToken.IsCancellationRequested
                                           && mobileError is DouyinParseException or HttpRequestException or IOException or TaskCanceledException or JsonException)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info(
                $"MyParser 抖音移动端原声详情不可用，尝试网页详情: music_id={musicId}, error={mobileError.GetType().Name}");
        }

        try
        {
            var query = BuildMusicDetailQuery(musicId, _guestSession.Get("msToken"));
            var signedUrl = "https://www.douyin.com/aweme/v1/web/music/detail/?" + query
                + "&a_bogus=" + Uri.EscapeDataString(ABogusSigner.Sign(query, DouyinConstants.UserAgent));
            using var detail = await GetJsonAsync(signedUrl, referer, cancellationToken, isMusicDetail: true);
            return DouyinMusicService.ParseDetail(detail.RootElement, musicId);
        }
        catch (Exception apiError) when (!cancellationToken.IsCancellationRequested
                                        && apiError is DouyinParseException or HttpRequestException or IOException or TaskCanceledException)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, referer);
                ApplySharePageHeaders(request);
                AddGuestCookies(request);
                using var response = await http.SendAsync(request, cancellationToken);
                _guestSession.Capture(response);
                if (response.IsSuccessStatusCode
                    && DouyinMusicService.TryParsePage(await response.Content.ReadAsStringAsync(cancellationToken), musicId) is { } result)
                    return result;
            }
            catch (Exception pageError) when (!cancellationToken.IsCancellationRequested
                                              && pageError is HttpRequestException or IOException or TaskCanceledException)
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning(
                    $"MyParser 抖音原声分享页读取失败: music_id={musicId}, error={pageError.GetType().Name}");
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async Task<JsonDocument> FetchAwemeDetailAsync(string awemeId, string originalUrl, List<string> phases, CancellationToken cancellationToken)
    {
        var referer = originalUrl.Contains("/note/", StringComparison.OrdinalIgnoreCase)
            ? $"https://www.douyin.com/note/{awemeId}"
            : $"https://www.douyin.com/video/{awemeId}";

        var ttwid = _guestSession.Get("ttwid") ?? TryGetCookieValue("ttwid");
        var msToken = TryGetCookieValue("msToken")
                      ?? await _msTokenProvider.GetAsync(ttwid, cancellationToken);
        _guestSession.Set("msToken", msToken);
        var verifyFp = TryGetCookieValue("s_v_web_id") ?? TryGetCookieValue("verifyFp") ?? TryGetCookieValue("fp");
        if (string.IsNullOrWhiteSpace(msToken))
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音动态 msToken 不可用，使用随机回退: has_ttwid={!string.IsNullOrWhiteSpace(ttwid)}, has_verifyFp={!string.IsNullOrWhiteSpace(verifyFp)}");
        }

        var query = BuildHjDetailQuery(
            awemeId,
            msToken,
            await GetWebIdAsync(referer, cancellationToken) ?? _guestSession.Get("user_unique_id") ?? _guestSession.Get("webid") ?? GenerateNumericWebId(),
            verifyFp ?? _guestSession.Get("s_v_web_id") ?? _guestSession.Get("verifyFp"));
        var unsignedUrl = "https://www.douyin.com/aweme/v1/web/aweme/detail/?" + query;
        var aBogus = ABogusSigner.Sign(query, DouyinConstants.UserAgent);
        var signedUrl = unsignedUrl + "&a_bogus=" + Uri.EscapeDataString(aBogus);
        var hjSignedUrl = signedUrl.Replace("https://www.douyin.com/", "https://www-hj.douyin.com/", StringComparison.OrdinalIgnoreCase);

        DouyinLoginRequiredException? loginRequired = null;
        void OnLoginRequired(DouyinLoginRequiredException error) => loginRequired = error;
        var doc = await TryGetAwemeDetailJsonAsync(signedUrl, referer, awemeId, "detail-video", OnLoginRequired, cancellationToken);
        if (doc is not null)
        {
            return doc;
        }

        doc = await TryGetAwemeDetailJsonAsync(hjSignedUrl, referer, awemeId, "detail-video-hj", OnLoginRequired, cancellationToken);
        if (doc is not null)
        {
            return doc;
        }

        if (!referer.Contains("/note/", StringComparison.OrdinalIgnoreCase))
        {
            var noteReferer = $"https://www.douyin.com/note/{awemeId}";
            doc = await TryGetAwemeDetailJsonAsync(signedUrl, noteReferer, awemeId, "detail-note", OnLoginRequired, cancellationToken);
            if (doc is not null)
            {
                return doc;
            }

            doc = await TryGetAwemeDetailJsonAsync(hjSignedUrl, noteReferer, awemeId, "detail-note-hj", OnLoginRequired, cancellationToken);
            if (doc is not null)
            {
                return doc;
            }
        }

        try
        {
            var ssrDoc = await FetchSharePageDataAsync(awemeId, originalUrl, cancellationToken);
            if (TryGetAwemeDetail(ssrDoc.RootElement, out _))
            {
                return ssrDoc;
            }

            ssrDoc.Dispose();
        }
        catch (DouyinParseException ex) when (ex is not DouyinContentUnavailableException)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音分享页备用解析失败: aweme_id={awemeId}, error={ex.Message}");
        }

        if (loginRequired is not null) throw loginRequired;
        throw new DouyinParseException("抖音游客解析失败：" + string.Join("; ", phases) + "; detail=未返回作品数据。请稍后重试或在插件的 Cookie 管理页面填写有效的抖音 Cookie。");
    }

    private async Task<JsonDocument?> TryGetAwemeDetailJsonAsync(string signedUrl, string referer, string awemeId,
        string source, Action<DouyinLoginRequiredException> onLoginRequired, CancellationToken cancellationToken)
    {
        try
        {
            var doc = await GetJsonAsync(signedUrl, referer, cancellationToken);
            if (TryGetAwemeDetail(doc.RootElement, out _))
            {
                return doc;
            }

            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音详情接口响应缺少作品数据: aweme_id={awemeId}, source={source}");
            doc.Dispose();
        }
        catch (Exception ex) when (CanTryAlternative(ex, cancellationToken))
        {
            if (ex is DouyinLoginRequiredException loginRequired) onLoginRequired(loginRequired);
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音详情接口失败，尝试备用解析: aweme_id={awemeId}, source={source}, error={ex.Message}");
        }

        return null;
    }

    private static bool CanTryAlternative(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && (exception is DouyinParseException || NetworkRetry.IsTransient(exception));

    private async Task<JsonDocument> FetchSharePageDataAsync(string awemeId, string originalUrl, CancellationToken cancellationToken)
    {
        var (_, doc) = await FetchSharePageHtmlAndDataAsync(awemeId, originalUrl, cancellationToken);
        return doc;
    }

    private async Task<(string Html, JsonDocument Doc)> FetchSharePageHtmlAndDataAsync(string awemeId, string originalUrl, CancellationToken cancellationToken)
    {
        var videoShareUrl = $"https://www.iesdouyin.com/share/video/{awemeId}/";
        var noteShareUrl = $"https://www.iesdouyin.com/share/note/{awemeId}/";
        var urls = (originalUrl.Contains("/note/", StringComparison.OrdinalIgnoreCase)
                ? new[] { noteShareUrl, videoShareUrl, originalUrl }
                : new[] { videoShareUrl, noteShareUrl, originalUrl })
            .Distinct(StringComparer.OrdinalIgnoreCase);
        Exception? lastNetworkError = null;
        DouyinContentUnavailableException? unavailable = null;
        foreach (var shareUrl in urls)
        {
            try
            {
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                using var request = new HttpRequestMessage(HttpMethod.Get, shareUrl);
                ApplySharePageHeaders(request);
                AddGuestCookies(request);
                using var response = await http.SendAsync(request, cancellationToken);
                _guestSession.Capture(response);
                if (shareUrl == originalUrl
                    && response.RequestMessage?.RequestUri is { } finalUri
                    && ShareLinkDomains.IsPlatformHost(SharePlatform.Douyin, finalUri.IdnHost)
                    && ExtractAwemeId(finalUri.AbsoluteUri) == awemeId
                    && (int)response.StatusCode is 404 or 410)
                {
                    unavailable = new DouyinContentUnavailableException($"抖音作品页面返回 HTTP {(int)response.StatusCode}。");
                    continue;
                }
                var html = await response.Content.ReadAsStringAsync(cancellationToken);
                _guestSession.CaptureHtml(html);
                if (response.IsSuccessStatusCode && TryExtractShareAweme(html, awemeId, out var doc))
                {
                    global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音分享页命中: aweme_id={awemeId}, endpoint={SafeEndpoint(shareUrl)}, elapsed_ms={stopwatch.ElapsedMilliseconds}");
                    return (html, doc);
                }

                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音分享页未命中: aweme_id={awemeId}, endpoint={SafeEndpoint(shareUrl)}, http={(int)response.StatusCode}, elapsed_ms={stopwatch.ElapsedMilliseconds}");
            }
            catch (Exception ex) when (NetworkRetry.IsTransient(ex) && !cancellationToken.IsCancellationRequested)
            {
                lastNetworkError = ex;
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音分享页网络失败，尝试备用入口: endpoint={SafeEndpoint(shareUrl)}, error={ex.Message}");
            }
        }
        if (unavailable is not null) throw unavailable;
        if (lastNetworkError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastNetworkError).Throw();
        throw new DouyinParseException("分享页未命中作品数据");
    }

    private static bool TryFindAwemeDetail(JsonElement value, out JsonElement aweme)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if ((string.Equals(property.Name, "aweme_detail", StringComparison.OrdinalIgnoreCase) || string.Equals(property.Name, "awemeDetail", StringComparison.OrdinalIgnoreCase)) && property.Value.ValueKind == JsonValueKind.Object)
                {
                    aweme = property.Value;
                    return true;
                }
                if (TryFindAwemeDetail(property.Value, out aweme)) return true;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) if (TryFindAwemeDetail(item, out aweme)) return true;
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith('{'))
            {
                try { using var nested = JsonDocument.Parse(text); if (TryFindAwemeDetail(nested.RootElement, out var nestedAweme)) { aweme = nestedAweme.Clone(); return true; } } catch (JsonException) { }
            }
        }
        aweme = default;
        return false;
    }

    private static bool TryExtractJsonValue(string source, int start, out string json)
    {
        while (start < source.Length && char.IsWhiteSpace(source[start])) start++;
        if (start >= source.Length || (source[start] != '{' && source[start] != '[')) { json = string.Empty; return false; }
        var depth = 0; var quoted = false; var escaped = false;
        for (var i = start; i < source.Length; i++)
        {
            var ch = source[i];
            if (quoted) { if (escaped) escaped = false; else if (ch == '\\') escaped = true; else if (ch == '"') quoted = false; continue; }
            if (ch == '"') quoted = true;
            else if (ch is '{' or '[') depth++;
            else if (ch is '}' or ']') { if (--depth == 0) { json = source[start..(i + 1)]; return true; } }
        }
        json = string.Empty;
        return false;
    }

    private async Task<DouyinParseResult> TryApplyUserProfileAsync(DouyinParseResult result, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.AuthorId) || !result.AuthorId.StartsWith("MS4w", StringComparison.Ordinal))
        {
            return result;
        }

        try
        {
            var query = BuildUserProfileQuery(result.AuthorId);
            var unsignedUrl = "https://www.douyin.com/aweme/v1/web/user/profile/other/?" + query;
            var aBogus = ABogusSigner.Sign(query, DouyinConstants.UserAgent);
            var signedUrl = unsignedUrl + "&a_bogus=" + Uri.EscapeDataString(aBogus);
            using var doc = await GetJsonAsync(signedUrl, "https://www.douyin.com/user/" + Uri.EscapeDataString(result.AuthorId), cancellationToken);
            var root = doc.RootElement;
            if (GetInt(root, "status_code") != 0 || !TryGetProperty(root, "user", out var user))
            {
                return result;
            }

            var followerCount = GetLong(user, "follower_count");
            var region = GetString(user, "ip_location") ?? GetString(user, "region");
            var avatar = ExtractAuthorAvatarUrl(user);
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音作者资料补全: aweme_id={result.AwemeId}, follower={followerCount}, region={region ?? ""}, avatar={(string.IsNullOrWhiteSpace(avatar) ? "" : "ok")}");
            return result with
            {
                AuthorFollowerCount = followerCount > 0 ? followerCount : result.AuthorFollowerCount,
                AuthorRegion = string.IsNullOrWhiteSpace(region) ? result.AuthorRegion : region,
                AuthorAvatarUrl = string.IsNullOrWhiteSpace(avatar) ? result.AuthorAvatarUrl : avatar,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or DouyinParseException or TaskCanceledException)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音作者资料补全失败: aweme_id={result.AwemeId}, error={ex.Message}");
            return result;
        }
    }

    private async Task<DouyinParseResult> TryApplyPublishCoverAsync(DouyinParseResult result, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.AuthorId) || !result.AuthorId.StartsWith("MS4w", StringComparison.Ordinal))
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音发布列表封面跳过: aweme_id={result.AwemeId}, reason=missing_sec_uid");
            return result;
        }

        try
        {
            var publishAweme = await TryFetchPublishAwemeAsync(result.AuthorId, result.AwemeId, cancellationToken);
            if (publishAweme is null)
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音发布列表封面未命中: aweme_id={result.AwemeId}, sec_uid={result.AuthorId}");
                return result;
            }

            var mergedResult = result;
            var publishParser = workParsers.FirstOrDefault(candidate => candidate.CanParse(publishAweme.Value));
            if (publishParser is not null)
            {
                var publishResult = publishParser.Parse(
                    publishAweme.Value,
                    result.AwemeId,
                    result.SourceUrl ?? $"https://www.douyin.com/note/{result.AwemeId}");
                if (result.IsGallery)
                {
                    mergedResult = MergeGalleryMediaDetail(result, publishResult, "publish-list");
                }
                else if (!publishResult.IsGallery)
                {
                    // Preserve the primary selection and add independently supplied
                    // download routes rather than discarding the publish-list video.
                    var qualities = result.Qualities.Concat(publishResult.Qualities)
                        .DistinctBy(quality => quality.Url, StringComparer.Ordinal).ToList();
                    mergedResult = result with { Qualities = qualities };
                }
            }

            var publishCover = ExtractPublishCoverUrl(publishAweme.Value);
            if (string.IsNullOrWhiteSpace(publishCover))
            {
                return mergedResult;
            }

            if (string.Equals(publishCover, mergedResult.CoverUrl, StringComparison.Ordinal))
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音发布列表封面已是当前封面: aweme_id={result.AwemeId}, url={publishCover}");
                return mergedResult;
            }

            if (!string.IsNullOrWhiteSpace(mergedResult.CoverUrl))
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音发布列表封面命中但保留详情封面: aweme_id={result.AwemeId}, keep={mergedResult.CoverUrl}, publish={publishCover}");
                return mergedResult with { CoverSource = "detail" };
            }

            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音详情封面为空，使用发布列表封面: aweme_id={result.AwemeId}, new={publishCover}");
            return mergedResult with { CoverUrl = publishCover, CoverSource = "publish" };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or DouyinParseException or TaskCanceledException)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音发布列表封面获取失败: aweme_id={result.AwemeId}, error={ex.Message}");
            return result;
        }
    }

    private async Task<DouyinParseResult> TryApplySearchCoverAsync(DouyinParseResult result, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.Title))
        {
            return result;
        }

        if (!string.IsNullOrWhiteSpace(result.CoverSource) && result.CoverSource.StartsWith("publish", StringComparison.Ordinal))
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音默认使用发布列表封面: aweme_id={result.AwemeId}, source={result.CoverSource}, skip_search_override=true, url={result.CoverUrl}");
            return result;
        }

        try
        {
            var searchCover = await TryFetchSearchCoverUrlAsync(result.Title, result.AwemeId, cancellationToken);
            if (string.IsNullOrWhiteSpace(searchCover))
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音搜索封面未命中: aweme_id={result.AwemeId}");
                return result;
            }

            if (CoverUrlScore(searchCover) <= CoverUrlScore(result.CoverUrl))
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音搜索封面未优于当前封面: aweme_id={result.AwemeId}, current_score={CoverUrlScore(result.CoverUrl)}, search_score={CoverUrlScore(searchCover)}");
                return result;
            }

            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音封面使用搜索高清图: aweme_id={result.AwemeId}, old={result.CoverUrl}, new={searchCover}");
            return result with { CoverUrl = searchCover, CoverSource = "search" };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or DouyinParseException or TaskCanceledException)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音搜索封面获取失败: aweme_id={result.AwemeId}, error={ex.Message}");
            return result;
        }
    }

    private static string? TryGetCookieValue(string name)
    {
        if (string.IsNullOrWhiteSpace(MyParserRuntime.DouyinCookie))
        {
            return null;
        }

        foreach (var part in MyParserRuntime.DouyinCookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = part.IndexOf('=');
            if (index <= 0)
            {
                continue;
            }

            if (string.Equals(part[..index].Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                return part[(index + 1)..].Trim();
            }
        }

        return null;
    }

    private async Task<string?> GetWebIdAsync(string referer, CancellationToken cancellationToken)
    {
        var cookieWebId = TryGetCookieValue("webid") ?? TryGetCookieValue("ttwid");
        if (!string.IsNullOrWhiteSpace(cookieWebId) && cookieWebId.All(char.IsDigit))
        {
            return cookieWebId;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://mcs.zijieapi.com/webid?aid=6383&sdk_version=5.1.24_dy");
            request.Headers.TryAddWithoutValidation("User-Agent", DouyinConstants.UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            request.Headers.TryAddWithoutValidation("Referer", DouyinConstants.HomeUrl);
            request.Headers.TryAddWithoutValidation("sec-ch-ua", "\"Chromium\";v=\"146\", \"Not-A.Brand\";v=\"24\", \"Google Chrome\";v=\"146\"");
            request.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
            request.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                app_id = 6383,
                url = referer,
                user_agent = DouyinConstants.UserAgent,
                referer = string.Empty,
                user_unique_id = string.Empty,
            }), Encoding.UTF8, "application/json");

            using var response = await http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            if (TryGetProperty(doc.RootElement, "web_id", out var webId) && webId.ValueKind == JsonValueKind.String)
            {
                var value = webId.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音 webid 获取成功: webid={value}");
                    return value;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TaskCanceledException)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音 webid 获取失败: error={ex.Message}");
        }

        return null;
    }

    private async Task<string?> TryFetchSearchCoverUrlAsync(string title, string awemeId, CancellationToken cancellationToken)
    {
        var keyword = BuildSearchKeyword(title);
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return null;
        }

        var query = BuildSearchItemQuery(keyword);
        var unsignedUrl = "https://www.douyin.com/aweme/v1/web/search/item/?" + query;
        var aBogus = ABogusSigner.Sign(query, DouyinConstants.UserAgent);
        var signedUrl = unsignedUrl + "&a_bogus=" + Uri.EscapeDataString(aBogus);

        using var doc = await GetJsonAsync(signedUrl, "https://www.douyin.com/search/" + Uri.EscapeDataString(keyword) + "?type=video", cancellationToken);
        var root = doc.RootElement;
        var statusCode = GetInt(root, "status_code");
        if (statusCode != 0)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音搜索封面接口异常: aweme_id={awemeId}, status_code={statusCode}, status_msg={GetString(root, "status_msg") ?? GetString(root, "message") ?? string.Empty}");
            return null;
        }

        if (!TryGetProperty(root, "data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (!TryGetProperty(item, "aweme_info", out var aweme) || aweme.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!string.Equals(GetString(aweme, "aweme_id"), awemeId, StringComparison.Ordinal))
            {
                continue;
            }

            var cover = ExtractSearchCoverUrl(aweme);
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音搜索封面命中: aweme_id={awemeId}, keyword={keyword}, cover={cover ?? string.Empty}");
            return cover;
        }

        return null;
    }

    private async Task<JsonElement?> TryFetchPublishAwemeAsync(string secUserId, string awemeId, CancellationToken cancellationToken)
    {
        long maxCursor = 0;
        for (var page = 1; page <= 3; page++)
        {
            var query = BuildUserPostQuery(secUserId, awemeId, maxCursor);
            var unsignedUrl = "https://www.douyin.com/aweme/v1/web/aweme/post/?" + query;
            var aBogus = ABogusSigner.Sign(query, DouyinConstants.UserAgent);
            var signedUrl = unsignedUrl + "&a_bogus=" + Uri.EscapeDataString(aBogus);
            var referer = $"https://www.douyin.com/user/{Uri.EscapeDataString(secUserId)}?vid={Uri.EscapeDataString(awemeId)}";

            using var doc = await GetJsonAsync(signedUrl, referer, cancellationToken);
            var root = doc.RootElement;
            var statusCode = GetInt(root, "status_code");
            if (statusCode != 0)
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音发布列表封面接口异常: aweme_id={awemeId}, page={page}, status_code={statusCode}, status_msg={GetString(root, "status_msg") ?? GetString(root, "message") ?? string.Empty}");
                return null;
            }

            if (TryGetProperty(root, "aweme_list", out var awemeList) && awemeList.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in awemeList.EnumerateArray())
                {
                    var itemId = GetString(item, "aweme_id");
                    if (!string.Equals(itemId, awemeId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var publishCover = ExtractPublishCoverUrl(item);
                    global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音发布列表作品命中: aweme_id={awemeId}, page={page}, cover={publishCover ?? string.Empty}");
                    return item.Clone();
                }
            }

            var hasMore = GetBool(root, "has_more");
            var nextCursor = GetLong(root, "max_cursor");
            if (!hasMore || nextCursor <= 0 || nextCursor == maxCursor)
            {
                break;
            }

            maxCursor = nextCursor;
        }

        return null;
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string referer, CancellationToken cancellationToken, bool isMusicDetail = false)
    {
        var session = _guestSession;
        using var request = new HttpRequestMessage(HttpMethod.Get, DouyinWebSignature.Apply(url, session));
        ApplyDefaultHeaders(request, referer);
        if (isMusicDetail && (session.Get("uifid") ?? session.Get("uifid_temp") ?? session.Get("uifidtemp")) is { Length: > 0 } uifid)
            request.Headers.TryAddWithoutValidation("uifid", uifid);
        var requestCookie = session.BuildCookieHeader();
        if (!string.IsNullOrWhiteSpace(requestCookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", requestCookie);
        }

        using var response = await http.SendAsync(request, cancellationToken);
        session.Capture(response);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (isMusicDetail) response.EnsureSuccessStatusCode();
            throw new DouyinParseException($"抖音接口请求失败：HTTP {(int)response.StatusCode}");
        }

        var contentType = response.Content.Headers.ContentType?.ToString() ?? string.Empty;
        var whaleAbortData = TryGetHeaderValue(response, "x-whale-throughput-abort-data");
        var whaleAbortText = TryDecodeBase64Utf8(whaleAbortData);
        if (body.Length == 0)
        {
            LogNonJsonResponse(url, referer, response, contentType, whaleAbortText, whaleAbortData, body);
            if (IsForceLoginAbort(whaleAbortText) || IsForceLoginAbort(whaleAbortData))
            {
                throw new DouyinLoginRequiredException(BuildForceLoginMessage());
            }

            throw new DouyinParseException("抖音接口返回 HTTP 200 空响应，可能被风控拦截。请在插件的 Cookie 管理页面更新抖音 Cookie 后重试。");
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            LogNonJsonResponse(url, referer, response, contentType, whaleAbortText, whaleAbortData, body);

            if (IsForceLoginAbort(whaleAbortText) || IsForceLoginAbort(whaleAbortData))
            {
                throw new DouyinLoginRequiredException(BuildForceLoginMessage());
            }

            throw new DouyinParseException("抖音接口返回的不是有效 JSON：" + ex.Message);
        }
    }

    private static void LogNonJsonResponse(string url, string referer, HttpResponseMessage response, string contentType, string? whaleAbortText, string? whaleAbortData, string body)
    {
        var forceLogin = IsForceLoginAbort(whaleAbortText) || IsForceLoginAbort(whaleAbortData);
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning(
            "MyParser 抖音接口返回非 JSON: "
            + $"endpoint={SafeEndpoint(url)}, referer={SafeEndpoint(referer)}, http={(int)response.StatusCode}, content_type={contentType}, body_length={body.Length}, whale_abort_present={!string.IsNullOrWhiteSpace(whaleAbortText) || !string.IsNullOrWhiteSpace(whaleAbortData)}, whale_force_login={forceLogin}");
    }

    private static string BuildRequestCookieWithoutMsToken()
    {
        if (string.IsNullOrWhiteSpace(MyParserRuntime.DouyinCookie)) return string.Empty;
        return string.Join("; ", MyParserRuntime.DouyinCookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !part.StartsWith("msToken=", StringComparison.OrdinalIgnoreCase)));
    }

    private void AddGuestCookies(HttpRequestMessage request)
    {
        var cookie = _guestSession.BuildCookieHeader();
        if (!string.IsNullOrWhiteSpace(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
    }

    private static string GenerateNumericWebId()
        => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString() + Random.Shared.Next(100000, 999999).ToString();

    private static string SafeEndpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "invalid";
        return uri.Host + uri.AbsolutePath;
    }

    private static string? TryGetHeaderValue(HttpResponseMessage response, string name)
    {
        return response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }

    private static string? TryDecodeBase64Utf8(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool IsForceLoginAbort(string? whaleAbortText)
    {
        return !string.IsNullOrWhiteSpace(whaleAbortText)
               && whaleAbortText.Contains("anonymous", StringComparison.OrdinalIgnoreCase)
               && (whaleAbortText.Contains("\"id\":53", StringComparison.OrdinalIgnoreCase)
                   || whaleAbortText.Contains("\"id\": 53", StringComparison.OrdinalIgnoreCase)
                   || whaleAbortText.Contains("\"id\":296", StringComparison.OrdinalIgnoreCase)
                   || whaleAbortText.Contains("\"id\": 296", StringComparison.OrdinalIgnoreCase)
                   || whaleAbortText.Contains("强制登录", StringComparison.OrdinalIgnoreCase)
                   || whaleAbortText.Contains("强登", StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildForceLoginMessage()
    {
        var hasTtwid = TryGetCookieValue("ttwid") is not null;
        var hasVerifyFp = TryGetCookieValue("s_v_web_id") is not null || TryGetCookieValue("verifyFp") is not null || TryGetCookieValue("fp") is not null;
        if (!hasTtwid || !hasVerifyFp)
        {
            return $"抖音接口触发强制登录/风控模型。当前游客 Cookie 安全态不完整：has_ttwid={hasTtwid}, has_s_v_web_id_or_verifyFp={hasVerifyFp}。请从浏览器 Network 请求头复制完整 Cookie（至少包含 ttwid、s_v_web_id/verifyFp）后重试。";
        }

        return "抖音接口要求登录后才能解析（服务端返回强制登录/风控模型）。请在插件的 Cookie 管理页面更新抖音 Cookie 后重试。";
    }

    private DouyinParseResult ParseAwemeDetail(JsonDocument doc, string fallbackAwemeId, string sourceUrl)
    {
        if (!TryGetAwemeDetail(doc.RootElement, out var aweme))
        {
            throw new DouyinParseException("响应中缺少 aweme_detail。 ");
        }

        var parser = workParsers.FirstOrDefault(i => i.CanParse(aweme));
        if (parser is null)
        {
            var awemeType = GetLong(aweme, "aweme_type");
            var mediaType = GetLong(aweme, "media_type");
            var imageCount = aweme.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array
                ? images.GetArrayLength()
                : 0;
            var hasVideo = aweme.TryGetProperty("video", out var video) && video.ValueKind == JsonValueKind.Object;
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 抖音作品类型暂不支持: aweme_id={fallbackAwemeId}, aweme_type={awemeType}, media_type={mediaType}, has_video={hasVideo}, image_count={imageCount}");
            throw new DouyinUnsupportedWorkTypeException("暂不支持的抖音作品类型。");
        }

        var result = parser.Parse(aweme, fallbackAwemeId, sourceUrl);
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音作品类型解析: aweme_id={result.AwemeId}, parser={parser.GetType().Name}, is_video={result.IsVideo}, is_gallery={result.IsGallery}");
        return result;
    }

    private static string BuildSearchKeyword(string title)
    {
        var keyword = Regex.Replace(title.ReplaceLineEndings(" "), @"#\S+", " ").Trim();
        keyword = Regex.Replace(keyword, @"\s+", " ");
        return keyword.Length <= 80 ? keyword : keyword[..80];
    }

    private string? _cachedSignDeviceId;
    private string? _cachedSignIid;

    private async Task<(string DeviceId, string Iid)> ResolveAppDeviceIdsAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_cachedSignDeviceId) && !string.IsNullOrWhiteSpace(_cachedSignIid))
        {
            return (_cachedSignDeviceId, _cachedSignIid);
        }

        try
        {
            var (deviceId, iid) = await SignServerClient.GetDeviceAsync(
                config.SignServerBaseUrl,
                "/v1/sign/dy/device",
                cancellationToken).ConfigureAwait(false);
            _cachedSignDeviceId = deviceId;
            _cachedSignIid = iid;
            return (deviceId, iid);
        }
        catch (InvalidOperationException ex)
        {
            throw new DouyinParseException(ex.Message);
        }
    }

    private async Task<(DouyinParseResult? Article, string? ResolvedUrl, string? AwemeId)> ResolveShareCommandAsync(
        string shareCommand,
        System.Diagnostics.Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        if (!config.DouyinParseShareCommandArticle)
        {
            throw new DouyinParseException("已关闭抖音口令图文解析。请在插件设置中启用【抖音】启用口令图文解析。");
        }
        if (string.IsNullOrWhiteSpace(config.SignServerBaseUrl))
        {
            throw new DouyinParseException("解析抖音口令需要先配置通用 Sign 服务地址（SignServerBaseUrl）。");
        }

        var (deviceId, iid) = await ResolveAppDeviceIdsAsync(cancellationToken).ConfigureAwait(false);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var query = BuildAppBaseQuery(nowMs, deviceId, iid);
        query["command"] = shareCommand;
        query["support_type"] = "16";
        query["clipboard_timestamp"] = (nowMs - 2000).ToString();
        query["patterns"] = "[\"email\",\"datetime\"]";
        query["start_from"] = string.Empty;

        var shareUrl = "https://aweme.snssdk.com/aweme/v2/platform/share/command/trans/?" + EncodeQuery(query);
        var baseHeaders = new Dictionary<string, string>
        {
            ["user-agent"] = "com.ss.android.ugc.aweme/400201 (Linux; U; Android 15; en_US; Pixel 9; Build/AD1A.240905.004)",
            ["accept"] = "application/json",
            ["accept-encoding"] = "gzip",
        };

        using var shareDoc = await SendSignedAppRequestAsync(shareUrl, HttpMethod.Get, baseHeaders, null, cancellationToken).ConfigureAwait(false);
        var root = shareDoc.RootElement;
        if (!root.TryGetProperty("status_code", out var statusEl) || statusEl.ValueKind != JsonValueKind.Number || statusEl.GetInt32() != 0)
        {
            throw new DouyinParseException("抖音口令解析接口未返回成功状态。");
        }

        var schema = root.TryGetProperty("schema", out var schemaEl) ? schemaEl.GetString() : null;
        var itemId = DouyinShareCommandExtractor.TryExtractArticleItemId(schema);
        if (itemId is not null)
        {
            var article = await FetchLongArticleAsync(itemId, stopwatch, cancellationToken).ConfigureAwait(false);
            return (article, article.SourceUrl, article.AwemeId);
        }

        var awemeId = schema is null ? null : ExtractAwemeId(schema);
        if (!string.IsNullOrWhiteSpace(awemeId))
        {
            return (null, $"https://www.douyin.com/video/{awemeId}", awemeId);
        }

        throw new DouyinUnsupportedWorkTypeException("该抖音口令暂不支持或未包含长图文/作品信息。");
    }

    private async Task<DouyinParseResult> FetchLongArticleAsync(
        string itemId,
        System.Diagnostics.Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var (deviceId, iid) = await ResolveAppDeviceIdsAsync(cancellationToken).ConfigureAwait(false);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var query = BuildAppBaseQuery(nowMs, deviceId, iid);
        var articleUrl = "https://search5-search-lq.amemv.com/aweme/v1/search/long_article/detail/?" + EncodeQuery(query);
        var form = new Dictionary<string, string>
        {
            ["keyword"] = itemId,
            ["search_source"] = "long_article",
            ["request_source"] = "690",
            ["count"] = "1",
            ["cursor"] = "0",
        };
        var bodyBytes = Encoding.UTF8.GetBytes(EncodeQuery(form));
        var baseHeaders = new Dictionary<string, string>
        {
            ["user-agent"] = "com.ss.android.ugc.aweme/400201 (Linux; U; Android 15; en_US; Pixel 9; Build/AD1A.240905.004)",
            ["accept"] = "application/json",
            ["accept-encoding"] = "gzip",
            ["content-type"] = "application/x-www-form-urlencoded; charset=UTF-8",
            ["x-ss-stub"] = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bodyBytes)),
        };

        using var doc = await SendSignedAppRequestAsync(articleUrl, HttpMethod.Post, baseHeaders, bodyBytes, cancellationToken).ConfigureAwait(false);
        var root = doc.RootElement;
        if (!root.TryGetProperty("status_code", out var statusEl) || statusEl.ValueKind != JsonValueKind.Number || statusEl.GetInt32() != 0)
        {
            throw new DouyinParseException("抖音长图文正文接口未返回成功状态。");
        }

        if (!root.TryGetProperty("business_config", out var bc)
            || !bc.TryGetProperty("extra", out var extra)
            || !extra.TryGetProperty("long_article_aweme", out var aweme))
        {
            throw new DouyinParseException("抖音长图文响应缺少正文数据。");
        }

        var awemeId = GetString(aweme, "aweme_id") ?? itemId;
        var title = GetString(aweme, "desc") ?? "抖音长图文";
        var createTime = GetLong(aweme, "create_time");
        var articleInfo = aweme.TryGetProperty("article_info", out var infoEl) && infoEl.ValueKind == JsonValueKind.Object ? infoEl : default;
        if (articleInfo.ValueKind != JsonValueKind.Object)
        {
            throw new DouyinParseException("抖音长图文响应缺少 article_info。");
        }

        string? markdown = null;
        if (articleInfo.TryGetProperty("article_content", out var contentEl))
        {
            if (contentEl.ValueKind == JsonValueKind.String)
            {
                var rawContent = contentEl.GetString();
                if (!string.IsNullOrWhiteSpace(rawContent))
                {
                    using var contentDoc = JsonDocument.Parse(rawContent);
                    markdown = GetString(contentDoc.RootElement, "markdown");
                }
            }
            else if (contentEl.ValueKind == JsonValueKind.Object)
            {
                markdown = GetString(contentEl, "markdown");
            }
        }

        if (string.IsNullOrWhiteSpace(markdown))
        {
            throw new DouyinParseException("抖音长图文 Markdown 正文为空。");
        }

        var blocks = DouyinArticleMarkdownParser.Parse(markdown);
        if (blocks.Count == 0)
        {
            throw new DouyinParseException("抖音长图文正文解析为空。");
        }

        var coverUrl = blocks.FirstOrDefault(b => b.Type == DouyinArticleBlockType.Image)?.Url;
        if (string.IsNullOrWhiteSpace(coverUrl) && aweme.TryGetProperty("video", out var videoEl) && videoEl.ValueKind == JsonValueKind.Object)
        {
            coverUrl = ExtractFirstUrlFromObject(videoEl, "cover") ?? ExtractFirstUrlFromObject(videoEl, "origin_cover");
        }

        string? authorName = null;
        string? authorId = null;
        string? authorAvatarUrl = null;
        long authorFollowers = 0;
        if (aweme.TryGetProperty("author", out var authorEl) && authorEl.ValueKind == JsonValueKind.Object)
        {
            authorName = GetString(authorEl, "nickname");
            authorId = GetString(authorEl, "uid") ?? GetString(authorEl, "sec_uid");
            authorAvatarUrl = ExtractFirstUrlFromObject(authorEl, "avatar_thumb") ?? ExtractFirstUrlFromObject(authorEl, "avatar_medium");
            authorFollowers = GetLong(authorEl, "follower_count");
        }

        long likes = 0, comments = 0, collects = 0, shares = 0;
        if (aweme.TryGetProperty("statistics", out var statsEl) && statsEl.ValueKind == JsonValueKind.Object)
        {
            likes = GetLong(statsEl, "digg_count");
            comments = GetLong(statsEl, "comment_count");
            collects = GetLong(statsEl, "collect_count");
            shares = GetLong(statsEl, "share_count");
        }

        var excerpt = DouyinArticleMarkdownParser.BuildExcerpt(blocks);
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 抖音口令长图文解析完成: item_id={awemeId}, blocks={blocks.Count}, elapsed_ms={stopwatch.ElapsedMilliseconds}");
        return new DouyinParseResult
        {
            AwemeId = awemeId,
            SourceUrl = $"https://www.douyin.com/note/{awemeId}",
            Title = title,
            Description = excerpt,
            AuthorName = authorName,
            AuthorId = authorId,
            AuthorAvatarUrl = authorAvatarUrl,
            AuthorFollowerCount = authorFollowers,
            CreateTimeUnixSeconds = createTime,
            CoverUrl = coverUrl,
            LikeCount = likes,
            CommentCount = comments,
            CollectCount = collects,
            ShareCount = shares,
            ArticleBlocks = blocks,
        };
    }

    private async Task<JsonDocument> SendSignedAppRequestAsync(
        string url,
        HttpMethod method,
        IReadOnlyDictionary<string, string> baseHeaders,
        byte[]? bodyBytes,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> signedHeaders;
        try
        {
            signedHeaders = await SignServerClient.SignAsync(
                config.SignServerBaseUrl,
                "/v1/sign/dy/",
                url,
                method.Method,
                baseHeaders,
                bodyBytes,
                cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new DouyinParseException(ex.Message);
        }

        using var request = new HttpRequestMessage(method, url);
        if (bodyBytes is not null)
        {
            request.Content = new ByteArrayContent(bodyBytes);
            if (signedHeaders.TryGetValue("content-type", out var ct))
            {
                request.Content.Headers.TryAddWithoutValidation("Content-Type", ct);
            }
        }

        foreach (var (key, value) in signedHeaders)
        {
            if (string.Equals(key, "content-type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            request.Headers.TryAddWithoutValidation(key, value);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new DouyinParseException($"抖音 App 接口返回 HTTP {(int)response.StatusCode}。");
        }

        return JsonDocument.Parse(bytes);
    }

    private static Dictionary<string, string> BuildAppBaseQuery(long nowMs, string deviceId, string iid) => new()
    {
        ["iid"] = iid,
        ["device_id"] = deviceId,
        ["ac"] = "5g",
        ["channel"] = "oppo_1128_64",
        ["aid"] = "1128",
        ["app_name"] = "aweme",
        ["version_code"] = "400200",
        ["version_name"] = "40.2.0",
        ["device_platform"] = "android",
        ["os"] = "android",
        ["ssmix"] = "a",
        ["device_type"] = "Pixel 9",
        ["device_brand"] = "Google",
        ["language"] = "en",
        ["os_api"] = "35",
        ["os_version"] = "15",
        ["manifest_version_code"] = "400201",
        ["resolution"] = "1080*2424",
        ["dpi"] = "420",
        ["_rticket"] = nowMs.ToString(),
        ["package"] = "com.ss.android.ugc.aweme",
        ["cpu_support64"] = "true",
        ["host_abi"] = "arm64-v8a",
        ["ts"] = (nowMs / 1000).ToString(),
    };

    private static string EncodeQuery(IReadOnlyDictionary<string, string> pairs)
        => string.Join('&', pairs.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));

    private static string? ExtractFirstUrlFromObject(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (!obj.TryGetProperty("url_list", out var urls) || urls.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var item in urls.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                return item.GetString();
            }
        }
        return null;
    }
}
