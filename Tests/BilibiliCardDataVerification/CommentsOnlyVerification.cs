using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Web;
using MyParser.Provider.BiliBili.Parsing;
using MyParser.Provider.Douyin.Parsing;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class CommentsOnlyVerification
{
    private const string DouyinId = "7713272565683157491";
    private static readonly Type PresenterType = typeof(BilibiliParseProvider).Assembly
        .GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;

    public static async Task RunAsync()
    {
        await Bilibili_CommandFetchesFirstPageAndRetainsPaginationAsync();
        await Douyin_CommandFetchesFirstPageAndRetainsPaginationAsync();
        await EmptyComments_AndRequestFailure_ShowDifferentNoticesAsync();
        Console.WriteLine("Comment command verification passed: Bilibili/Douyin, automatic comments on/off, first page, existing comments, counts, pagination, empty/error notices.");
    }

    private static PluginConfig Config(bool automatic) => new()
    {
        BilibiliFetchComments = automatic, DouyinFetchComments = automatic,
        BilibiliCommentCount = 2, DouyinCommentCount = 3, PreferCommentsWithImages = false,
        CommentReplyPreviewCount = 0, NetworkRetryCount = 0,
    };

    private static async Task Bilibili_CommandFetchesFirstPageAndRetainsPaginationAsync()
    {
        foreach (var automatic in new[] { false, true })
        {
            var requests = 0;
            using var transport = new MetadataHandler
            {
                CommentResponse = request =>
                {
                    var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
                    var first = ++requests == 1;
                    Check(query["oid"] == "117412796039538", "Bilibili lost the video's aid.");
                    Check(query["pagination_str"] == (first ? "{\"offset\":\"\"}" : "{\"offset\":\"next+ cursor\\\"\"}"),
                        "Bilibili did not request the first page or preserve its opaque continuation cursor.");
                    Check(request.Headers.GetValues("Cookie").Single().Contains("SESSDATA=verification"), "Bilibili lost its Cookie.");
                    return first
                        ? """{"code":0,"data":{"top_replies":[{"rpid":1,"content":{"message":"pinned"}}],"replies":[{"rpid":2,"content":{"message":"first"}},{"rpid":3,"content":{"message":"buffered"}}],"cursor":{"is_end":false,"pagination_reply":{"next_offset":"next+ cursor\""}}}}"""
                        : """{"code":0,"data":{"replies":[{"rpid":4,"content":{"message":"last"}}],"cursor":{"is_end":true}}}""";
                },
            };
            using var http = new HttpClient(transport);
            var config = Config(automatic);
            using var provider = new BilibiliParseProvider(new BilibiliParser(config, http));
            using var session = new CommentSession(provider, config);
            await session.ParseAsync("https://www.bilibili.com/video/BV1rxp86jEYH/");
            Check(requests == 1, "Bilibili command must fetch one first page, reusing comments already obtained by parsing.");
            session.AssertPage(0, "pinned", "first");
            Check(session.Renderer.Pages[0].Content.Count(block => block.Attributes.GetValueOrDefault("category") == "comment_overflow") == 1,
                "Bilibili first page lost its buffered comment.");
            await session.NextAsync();
            Check(requests == 1, "Bilibili buffered comments must not trigger another API request.");
            session.AssertPage(1, "buffered");
            await session.NextAsync();
            Check(requests == 2, "Bilibili continuation must fetch exactly one page.");
            session.AssertPage(2, "last");
            Check(session.Renderer.Pages[2].Attributes["comment_has_more"] == "False", "Bilibili final page retained a next-page hint.");
            session.AssertOnlyCommentImages(3);
        }
    }

    private static async Task Douyin_CommandFetchesFirstPageAndRetainsPaginationAsync()
    {
        var cookie = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!.GetProperty("DouyinCookie")!;
        var previous = cookie.GetValue(null);
        cookie.SetValue(null, "sessionid=verification; msToken=fixture-token; ttwid=fixture-ttwid");
        try
        {
            foreach (var automatic in new[] { false, true })
            {
                var requests = 0;
                using var http = new HttpClient(new ResponseHandler(request =>
                {
                    if (request.RequestUri!.AbsolutePath == "/aweme/v1/aweme/detail/")
                        return JsonSerializer.Serialize(new
                        {
                            aweme_detail = new
                            {
                                aweme_id = DouyinId, desc = "video",
                                author = new { uid = "123", nickname = "author" },
                                video = new { play_addr = new { url_list = new[] { "https://example.com/video.mp4" } } },
                            },
                        });
                    if (request.RequestUri.AbsolutePath == "/aweme/v1/web/search/item/")
                        return """{"status_code":0,"data":[]}""";
                    Check(request.RequestUri.AbsolutePath == "/aweme/v1/web/comment/list/", "Unexpected Douyin endpoint.");
                    var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
                    var first = ++requests == 1;
                    Check(query["cursor"] == (first ? "0" : "20") && query["aweme_id"] == DouyinId && query["count"] == "3",
                        "Douyin must request cursor=0 and use its own configured count, then advance to cursor=20.");
                    Check(request.Headers.GetValues("Cookie").Single().Contains("sessionid=verification"), "Douyin lost its Cookie.");
                    return JsonSerializer.Serialize(new
                    {
                        status_code = 0, cursor = first ? 20 : 40, has_more = first ? 1 : 0,
                        comments = Enumerable.Range(first ? 1 : 4, 3).Select(i => new
                        {
                            cid = i.ToString(), text = "comment-" + i, user = new { uid = "123", nickname = "reader" },
                        }),
                    });
                }));
                var config = Config(automatic);
                using var provider = new DouyinParseProvider(new DouyinParser(config, http));
                using var session = new CommentSession(provider, config);
                await session.ParseAsync(DouyinId);
                Check(requests == 1, "Douyin command must fetch one first page, reusing comments already obtained by parsing.");
                session.AssertPage(0, "comment-1", "comment-2", "comment-3");
                await session.NextAsync();
                Check(requests == 2, "Douyin continuation must fetch exactly one page.");
                session.AssertPage(1, "comment-4", "comment-5", "comment-6");
                Check(session.Renderer.Pages[1].Attributes["comment_has_more"] == "False", "Douyin final page retained a next-page hint.");
                foreach (var cursor in new[] { "-1", "invalid" })
                    Check(await provider.FetchCommentsPageAsync(session.Renderer.Pages[0], cursor, 3) is null && requests == 2,
                        "An invalid Douyin cursor must not restart pagination.");
                session.AssertOnlyCommentImages(2);
            }
        }
        finally { cookie.SetValue(null, previous); }
    }

    private static async Task EmptyComments_AndRequestFailure_ShowDifferentNoticesAsync()
    {
        foreach (var failure in new[] { false, true })
        {
            using var transport = new MetadataHandler
            {
                CommentResponse = _ => failure ? """{"code":-352,"message":"rate limited"}"""
                    : """{"code":0,"data":{"replies":[],"cursor":{"is_end":true}}}""",
            };
            using var http = new HttpClient(transport);
            var config = Config(false);
            using var provider = new BilibiliParseProvider(new BilibiliParser(config, http));
            using var session = new CommentSession(provider, config);
            await session.ParseAsync("https://www.bilibili.com/video/BV1rxp86jEYH/");
            Check(session.Host.Notices.SequenceEqual(new[] { failure ? "评论获取失败" : "未获取到评论" }),
                "An API failure must not be reported as an empty comment section or disabled automatic fetching.");
            session.AssertOnlyCommentImages(0);
        }
    }

    private sealed class CommentSession : IDisposable
    {
        public CapturingRenderer Renderer { get; } = new();
        public RecordingHostServices Host { get; }
        private readonly RecordingMessageContext _messages;
        private readonly IProviderMessageHandler _presenter;
        private readonly MessageEvent _source = new()
        {
            Platform = "qq", InstanceId = "comments-test", Channel = new Channel("group", ChannelType.Group),
            MessageId = "command", Sender = new User("tester"), Segments = [],
        };

        public CommentSession(IParseProvider provider, PluginConfig config)
        {
            var messages = DispatchProxy.Create<IMessageContext, RecordingMessageContext>();
            _messages = (RecordingMessageContext)messages;
            var bot = DispatchProxy.Create<IBotContext, RecordingBotContext>();
            ((RecordingBotContext)bot).Messages = messages;
            var services = DispatchProxy.Create<IProviderHostServices, RecordingHostServices>();
            Host = (RecordingHostServices)services;
            _presenter = (IProviderMessageHandler)Activator.CreateInstance(PresenterType,
                [new ProviderMessageHandlerContext(bot, config, provider, services, Renderer)])!;
        }

        public Task ParseAsync(string text) => _presenter.ParseAndReplyAsync(_source, text, mode: ParseRequestMode.CommentsOnly);
        public Task NextAsync() => _messages.Handler!(_source with
        {
            MessageId = "next", Segments = [new QuoteSegment("card-1"), new TextSegment("下一页")],
        });
        public void AssertPage(int index, params string[] expected) => Check(Renderer.Pages[index].Content
            .Where(block => block.Attributes.GetValueOrDefault("category") == "comment").Select(block => block.Text).SequenceEqual(expected),
            "Unexpected comments or wrong platform comment count.");
        public void AssertOnlyCommentImages(int count) => Check(Host.Messages.SequenceEqual(Enumerable.Repeat("image", count)),
            "Comments-only mode must not download media or send video/cover messages.");
        public void Dispose() => _presenter.Dispose();
    }

    private sealed class CapturingRenderer : IProviderMediaCardRenderer
    {
        public List<ParsedMedia> Pages { get; } = [];
        public Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default)
        {
            Check(purpose == ProviderCardPurpose.Comments, "Comments-only mode must not render a video cover.");
            Pages.Add(media);
            return Task.FromResult<string?>("base64://comments");
        }
    }

    private sealed class ResponseHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(respond(request)) });
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
