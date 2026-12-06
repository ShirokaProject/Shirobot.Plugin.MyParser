using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Web;
using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Parsing;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class DouyinStoryVerification
{
    private const string Id = "7713272565683157491";
    private const string Short = "https://v.douyin.com/48ds8dAFo9Q/";
    private const string Direct = "https://www.douyin.com/video/" + Id + "?from=share";
    private const string Cookie = "sessionid=story-fixture; ttwid=story-fixture";
    private const string PlayUrl = "https://aweme.snssdk.com/aweme/v1/play/?video_id=story-video-id&ratio=1080p&line=0";

    public static async Task VerifyAsync()
    {
        await ShortLink_WithCookie_UsesLocationAndAppDetailAsync();
        await BareId_ExplicitOnly_UsesAppDetailAsync();
        await InvalidDetailOrRedirect_IsRejectedAsync();
        await AppFailure_OrdinaryVideoStillUsesSharePageAsync();
        await FilteredStory_ContinuesToWebDetailAsync();
        await Cancellation_DoesNotRequestFallbackAsync();
        Console.WriteLine("Douyin limited story verification passed.");
    }

    private static async Task ShortLink_WithCookie_UsesLocationAndAppDetailAsync()
    {
        using var cookies = new CookieScope(Cookie);
        foreach (var (playProperty, detailProperty, storyProperty, intermediateHop) in new[]
        {
            ("play_addr", "aweme_detail", "is_story", false),
            ("play_addr_h264", "aweme", "is_25_story", true),
            ("play_addr", "aweme_detail", "is_24_story", false),
        })
        {
            var requests = new List<string>();
            using var http = new HttpClient(new StubHandler(request =>
            {
                var uri = request.RequestUri!;
                requests.Add(uri.GetLeftPart(UriPartial.Path));
                if (uri.Host == "v.douyin.com")
                {
                    Check(request.Options.TryGetValue(SafeHttpTransport.FollowRedirects, out var follow) && !follow,
                        "Short links must read Location instead of fetching the landing page.");
                    Check(!request.Headers.Contains("Cookie"), "The web Cookie belongs on the App detail request.");
                    var redirect = new HttpResponseMessage(HttpStatusCode.Redirect)
                    {
                        RequestMessage = request,
                        Content = new UnreadableContent(),
                    };
                    redirect.Headers.Location = new Uri(intermediateHop && requests.Count == 1 ? "/second/" : Direct,
                        UriKind.RelativeOrAbsolute);
                    return redirect;
                }
                CheckAppRequest(request);
                return Reply(request, Detail(playProperty, detailProperty, storyProperty));
            }));
            using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig
            {
                SignServerBaseUrl = "", DouyinFetchComments = false,
            }, http));
            var media = await provider.ParseAsync(Short);
            Check(requests.Count == (intermediateHop ? 3 : 2)
                  && requests[^1] == "https://aweme.snssdk.com/aweme/v1/aweme/detail/",
                "The story must use only short-link headers and App JSON, without SSR or a Sign server.");
            Check(media.Kind == ParsedMediaKind.Video && media.MediaId == Id && media.SourceUrl == Direct
                  && media.Title == "江流儿Camelia的限时日常" && media.AuthorName == "江流儿Camelia",
                "Story identity or metadata was lost.");
            Check(media.Assets[0].Url == PlayUrl && media.Assets[0].RequestHeaders["Cookie"] == Cookie
                  && media.Assets.Any(asset => asset.Url == "https://example.com/story.mp4"),
                "The URI play route must be preferred while retaining supplied video routes and download credentials.");
            Check(media.Attributes["is_story"] == "True"
                  && media.Attributes["is_25_story"] == (storyProperty == "is_25_story" ? "True" : "False"),
                "Daily-story flags were not preserved.");
        }
    }

    private static async Task FilteredStory_ContinuesToWebDetailAsync()
    {
        using var cookies = new CookieScope(Cookie);
        var webCalls = 0;
        using var http = new HttpClient(new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/aweme/v1/aweme/detail/") return Reply(request, "");
            if (uri.AbsolutePath == "/aweme/v1/web/aweme/detail/")
            {
                webCalls++;
                Check(request.Headers.Contains("Cookie"), "Story web fallback must retain the configured Cookie.");
                return Reply(request, Detail());
            }
            if (uri.AbsolutePath.Contains("/share/") || uri == new Uri(Direct))
                return Reply(request, "<script>window._ROUTER_DATA=" + JsonSerializer.Serialize(new
                {
                    aweme_id = Id, filter_reason = "story_25_filter", notice = "",
                }) + ";</script>");
            return Reply(request, "{}");
        }));
        using var parser = new DouyinParser(new PluginConfig { DouyinFetchComments = false }, http);
        var story = await parser.ParseAsync(Direct);
        Check(webCalls == 1 && story.IsStory && story.AwemeId == Id && story.VideoUrl == PlayUrl,
            "A story filter object must not stop fallback with UnsupportedContent.");
    }

    private static async Task BareId_ExplicitOnly_UsesAppDetailAsync()
    {
        using var cookies = new CookieScope(Cookie);
        var calls = 0;
        using var http = new HttpClient(new StubHandler(request =>
        {
            calls++;
            CheckAppRequest(request);
            return Reply(request, Detail());
        }));
        using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig(), http));
        var registry = new ParseProviderRegistry([provider]);
        Check(registry.FindProvider(" " + Id + " ", isAutoParse: false, out var normalized) == provider && normalized == Id,
            "An explicit parse request must accept a bare work ID without losing precision.");
        Check(registry.FindProvider(Id, isAutoParse: true, out _) is null
              && !provider.CanHandle("12345") && !provider.CanHandle("0" + Id),
            "Ordinary numeric chat messages and invalid IDs must not trigger automatic parsing.");
        var media = await provider.ParseAsync(normalized);
        Check(calls == 1 && media.MediaId == Id && media.Assets[0].Url == PlayUrl
              && media.SourceUrl == $"https://www.iesdouyin.com/share/video/{Id}/",
            "Bare IDs must go straight to App detail, without requesting a share page.");
    }

    private static async Task InvalidDetailOrRedirect_IsRejectedAsync()
    {
        using var cookies = new CookieScope("");
        foreach (var body in new[]
        {
            "", "{\"aweme_detail\":null}",
            Detail().Replace(Id, "7713272565683157492", StringComparison.Ordinal),
            JsonSerializer.Serialize(new { aweme_detail = new { aweme_id = Id, filter_reason = "story_25_filter" } }),
            JsonSerializer.Serialize(new { aweme = new { aweme_id = Id, filter_reason = "story_25_filter" } }),
        })
        {
            var calls = 0;
            using var http = new HttpClient(new StubHandler(request => { calls++; return Reply(request, body); }));
            using var parser = new DouyinParser(new PluginConfig(), http);
            await ExpectParseErrorAsync(() => parser.ParseAsync(Id), "Cookie");
            Check(calls == 1, "A missing or mismatched detail must not return another work or start SSR retries for bare IDs.");
        }

        using var redirectHttp = new HttpClient(new StubHandler(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect) { RequestMessage = request, Content = new UnreadableContent() };
            response.Headers.Location = new Uri("https://example.com/video/" + Id);
            return response;
        }));
        using var redirectParser = new DouyinParser(new PluginConfig(), redirectHttp);
        await ExpectParseErrorAsync(() => redirectParser.ParseAsync(Short), "无效的作品地址");
    }

    private static async Task AppFailure_OrdinaryVideoStillUsesSharePageAsync()
    {
        using var cookies = new CookieScope(Cookie);
        var calls = 0;
        using var http = new HttpClient(new StubHandler(request =>
        {
            calls++;
            if (request.RequestUri!.Host == "aweme.snssdk.com") return Reply(request, "{}");
            Check(request.RequestUri.AbsolutePath == $"/share/video/{Id}/", "Ordinary videos must retain their share-page fallback.");
            return Reply(request, "<script>window._ROUTER_DATA=" + JsonSerializer.Serialize(new
            {
                aweme_id = Id,
                video = new { play_addr = new { uri = "normal-video", url_list = new[] { "https://example.com/normal.mp4" } } },
            }) + ";</script>");
        }));
        using var parser = new DouyinParser(new PluginConfig { DouyinFetchComments = false }, http);
        var video = await parser.ParseAsync(Direct);
        Check(calls == 2 && !video.IsStory && video.VideoUrl == "https://example.com/normal.mp4",
            "App failure must preserve ordinary-video parsing and its original CDN preference.");
    }

    private static async Task Cancellation_DoesNotRequestFallbackAsync()
    {
        using var cookies = new CookieScope(Cookie);
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        using var http = new HttpClient(new StubHandler(_ =>
        {
            calls++;
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }));
        using var parser = new DouyinParser(new PluginConfig(), http);
        try { await parser.ParseAsync(Direct, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested && calls == 1) { return; }
        throw new InvalidOperationException("Cancellation must propagate without requesting another endpoint.");
    }

    private static void CheckAppRequest(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var query = HttpUtility.ParseQueryString(uri.Query);
        Check(uri.Host == "aweme.snssdk.com" && uri.AbsolutePath == "/aweme/v1/aweme/detail/"
              && query["aweme_id"] == Id && query["aid"] == "1128" && query["version_code"] == "380700"
              && query["device_platform"] == "android" && query["channel"] == "googleplay",
            "App detail must use the resolved ID and the script's unsigned Android request profile.");
        Check(request.Headers.GetValues("Cookie").Single() == Cookie
              && request.Headers.UserAgent.ToString().Contains("com.ss.android.ugc.aweme/380700", StringComparison.Ordinal)
              && !uri.Query.Contains("a_bogus", StringComparison.Ordinal) && !request.Headers.Contains("X-Gorgon"),
            "App detail must receive the configured web Cookie and App User-Agent without Sign headers.");
    }

    private static string Detail(string playProperty = "play_addr", string detailProperty = "aweme_detail", string storyProperty = "is_story") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["status_code"] = 0,
            ["aweme_detail"] = null,
            [detailProperty] = new Dictionary<string, object>
            {
                ["aweme_id"] = long.Parse(Id), ["desc"] = "江流儿Camelia的限时日常", [storyProperty] = 1,
                ["author"] = new { nickname = "江流儿Camelia", sec_uid = "MS4w-story-author" },
                ["video"] = new Dictionary<string, object>
                {
                    [playProperty] = new { uri = "story-video-id", url_list = new[] { "https://example.com/story.mp4" } },
                },
            },
        });

    private static async Task ExpectParseErrorAsync(Func<Task<DouyinParseResult>> action, string expected)
    {
        try { await action(); }
        catch (DouyinParseException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected parse error: " + expected);
    }

    private static HttpResponseMessage Reply(HttpRequestMessage request, string body) =>
        new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(body) };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CookieScope : IDisposable
    {
        private static readonly PropertyInfo Property = typeof(PluginConfig).Assembly
            .GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!.GetProperty("DouyinCookie")!;
        private readonly object? _previous = Property.GetValue(null);
        public CookieScope(string cookie) => Property.SetValue(null, cookie);
        public void Dispose() => Property.SetValue(null, _previous);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }

    private sealed class UnreadableContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The short-link response body must not be read.");
        protected override bool TryComputeLength(out long length) { length = 1; return true; }
    }
}
