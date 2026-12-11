using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MyParser.Provider.BiliBili.Infrastructure;
using MyParser.Provider.BiliBili.Parsing;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class BilibiliCommentVerification
{
    private const string MixinKey = "0123456789abcdef0123456789abcdef";

    public static async Task RunAsync()
    {
        using var handler = new CommentHandler();
        using var http = new HttpClient(handler);
        var serviceType = typeof(BilibiliWbiSigner).Assembly.GetType(
            "MyParser.Provider.BiliBili.Services.BilibiliCommentService", throwOnError: true)!;
        var service = Activator.CreateInstance(serviceType, http, (CancellationToken _) => Task.FromResult(MixinKey))!;
        var fetch = (Task)serviceType.GetMethod("FetchAsync")!.Invoke(service,
            [170001L, null, "https://www.bilibili.com/video/BV1ZZZZZZZZZ/", 2, CancellationToken.None, 0, false, null])!;
        await fetch;
        if (handler.Pages != 2) throw new InvalidOperationException("The comment cursor did not advance to page two.");
        await VerifyCardRepliesAsync();
        Console.WriteLine("Bilibili comment signature and card reply pagination checks passed.");
    }

    private static async Task VerifyCardRepliesAsync()
    {
        var requests = 0;
        using var handler = new MetadataHandler
        {
            CommentResponse = request =>
            {
                var query = Uri.UnescapeDataString(request.RequestUri!.Query);
                if (++requests == 1)
                {
                    Check(query.Contains("""pagination_str={"offset":""}"""), "Expected the initial comment cursor.");
                    return """
                        {"code":0,"data":{"replies":[{"rpid":1,"content":{"message":"first"}},
                        {"rpid":2,"content":{"message":"second"}},{"rpid":3,"content":{"message":"buffered"}}],
                        "cursor":{"is_end":false,"pagination_reply":{"next_offset":"next+ cursor\""}}}}
                        """;
                }
                Check(requests == 2 && query.Contains("""pagination_str={"offset":"next+ cursor\""}"""),
                    "The opaque Bilibili cursor was lost or changed.");
                return """
                    {"code":0,"data":{"replies":[{"rpid":4,"content":{"message":"after cursor"}},
                    {"rpid":5,"content":{"message":"last"}}],"cursor":{"is_end":true}}}
                    """;
            },
        };
        using var http = new HttpClient(handler);
        var config = new PluginConfig { BilibiliCommentCount = 2, DouyinCommentCount = 1, PreferCommentsWithImages = false };
        using var provider = new BilibiliParseProvider(new BilibiliParser(config, http));
        var media = await provider.ParseAsync("https://www.bilibili.com/video/BV1ZZZZZZZZZ/");
        AssertPage(media, true, "first", "second");
        Check(requests == 1, "Parsing fetched more comment pages than needed.");

        var messages = DispatchProxy.Create<IMessageContext, RecordingMessageContext>();
        var subscriptions = (RecordingMessageContext)messages;
        var bot = DispatchProxy.Create<IBotContext, RecordingBotContext>();
        ((RecordingBotContext)bot).Messages = messages;
        var host = DispatchProxy.Create<IProviderHostServices, RecordingHostServices>();
        var renderer = new CapturingCommentRenderer();
        var presenterType = typeof(BilibiliParseProvider).Assembly.GetType(
            "Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
        using var presenter = (IDisposable)Activator.CreateInstance(presenterType,
            [new ProviderMessageHandlerContext(bot, config, provider, host, renderer)])!;
        var source = new MessageEvent
        {
            Platform = "qq", InstanceId = "test-bot", Channel = new Channel("group-a", ChannelType.Group),
            MessageId = "source", Sender = new User("tester"), Segments = [],
        };
        await (Task)presenterType.GetMethod("PresentCommentsOnlyAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(presenter, [source, media, CancellationToken.None])!;
        AssertPage(renderer.Pages.Single(), true, "first", "second");
        renderer.Pages.Clear();
        Check(subscriptions.Subscription?.Reference.MessageId == "card-1", "First card did not register pagination.");
        var firstReply = source with { MessageId = "next-1", Segments = [new QuoteSegment("card-1"), new TextSegment("下一页")] };
        await subscriptions.Handler!(firstReply);
        AssertPage(renderer.Pages.Single(), true, "buffered");
        Check(requests == 1 && subscriptions.Subscription?.Reference.MessageId == "card-1",
            "Buffered paging made an API request or did not register the new card.");
        await subscriptions.Handler!(firstReply with
        {
            MessageId = "next-2", Segments = [new QuoteSegment("card-1"), new TextSegment("下一页")],
        });
        AssertPage(renderer.Pages[1], false, "after cursor", "last");
        Check(requests == 2, "The next card did not fetch exactly one API page.");
        await subscriptions.Handler!(firstReply with
        {
            MessageId = "next-3", Segments = [new QuoteSegment("card-1"), new TextSegment("下一页")],
        });
        Check(requests == 2 && renderer.Pages.Count == 2 && ((RecordingHostServices)host).Notices.Last() == "评论已到底",
            "The final card did not stop pagination with an end-of-comments notice.");
    }

    private static void AssertPage(ParsedMedia media, bool hasMore, params string[] expected)
    {
        var comments = media.Content.Where(block => block.Attributes.GetValueOrDefault("category") == "comment");
        Check(comments.Select(block => block.Text).SequenceEqual(expected), "Unexpected visible comments.");
        Check(media.Attributes.GetValueOrDefault("comment_has_more") == hasMore.ToString(), "Unexpected next-page hint.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CapturingCommentRenderer : IProviderMediaCardRenderer
    {
        public List<ParsedMedia> Pages { get; } = [];
        public Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default)
        {
            Check(purpose == ProviderCardPurpose.Comments, "Expected a comment card.");
            Pages.Add(media);
            return Task.FromResult<string?>("base64://comments");
        }
    }

    private sealed class CommentHandler : HttpMessageHandler
    {
        public int Pages { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var firstPage = ++Pages == 1;
            var pagination = firstPage
                ? "%7B%22offset%22%3A%22%22%7D"
                : "%7B%22offset%22%3A%22next%2B%20cursor%5C%22%22%7D";
            var prefix = $"mode=3&oid=170001&pagination_str={pagination}&plat=1"
                         + (firstPage ? "&seek_rpid=" : "") + "&type=1&web_location=1315875&wts=";
            var query = request.RequestUri!.Query[1..];
            var parts = query.Split("&w_rid=", StringSplitOptions.None);
            if (request.RequestUri.AbsolutePath != "/x/v2/reply/wbi/main" || parts.Length != 2
                || !parts[0].StartsWith(prefix, StringComparison.Ordinal) || !long.TryParse(parts[0][prefix.Length..], out _))
                throw new InvalidOperationException("Unexpected comment request query.");
            var expectedHash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(parts[0] + MixinKey)));
            if (parts[1] != expectedHash)
                throw new InvalidOperationException("Comment signature does not match the transmitted query.");

            var json = firstPage
                ? """{"code":0,"data":{"replies":[{"rpid":1,"content":{"message":"first"}}],"cursor":{"is_end":false,"pagination_reply":{"next_offset":"next+ cursor\""}}}}"""
                : """{"code":0,"data":{"replies":[{"rpid":2,"content":{"message":"second"}}],"cursor":{"is_end":true}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
