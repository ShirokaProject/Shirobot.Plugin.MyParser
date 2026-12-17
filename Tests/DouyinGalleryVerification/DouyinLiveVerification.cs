using System.Net;
using System.Text.Json;
using MyParser.Provider.Douyin;
using MyParser.Provider.Douyin.Parsing;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Parsing;

internal static class DouyinLiveVerification
{
    private const string WebUrl = "https://live.douyin.com/123456";
    private const string RoomId = "7718705928854063914";
    private const string ShareUrl = "https://webcast.amemv.com/douyin/webcast/reflow/" + RoomId;
    private const string BestStream = "https://cdn.example.com/hd/index.m3u8?a=1&b=2";

    internal static async Task RunAsync()
    {
        foreach (var scenario in new[] { "web", "short", "offline", "disabled", "development", "no-stream" })
        {
            var config = new PluginConfig
            {
                SendBilibiliLiveReplayClip = false, SendDouyinLiveReplayClip = scenario != "disabled",
                DevelopmentMode = scenario == "development",
            };
            using var http = new HttpClient(new LiveHandler(scenario));
            using var provider = new DouyinParseProvider(new DouyinParser(config, http));
            var module = new DouyinProviderModule();
            var url = scenario switch { "web" => WebUrl + "?from=share", "short" => "https://v.douyin.com/sample/", _ => ShareUrl };
            if (!provider.CanHandle(url) || provider.CanHandle("https://live.douyin.com/"))
                throw new Exception("Douyin must match room links and skip the live directory.");

            var events = new List<string>();
            var host = SoundReplyProxy.Create<IProviderHostServices>((method, args) =>
            {
                switch (method)
                {
                    case "ReactAsync": return Task.CompletedTask;
                    case "BuildProviderImageAsync": return Task.FromResult(new ProviderImageBuildResult("", null));
                    case "RenderCardUriAsync":
                        var model = (MediaCardViewModel)args[0]!;
                        if (!model.IsDouyin || model.Title != "直播测试" || model.AuthorName != "主播甲"
                            || model.BadgeText != (scenario == "offline" ? "未开播" : "直播中")
                            || !model.Meta.Contains("房间号 123456")
                            || model.Metrics.Any(m => m.Label == "在线观众" && m.Value == "35") != (scenario != "offline"))
                            throw new Exception("Incorrect live card: " + scenario);
                        return Task.FromResult("base64://live-card");
                    case "SendSegmentsAsync":
                        var segments = (IReadOnlyList<MessageSegment>)args[1]!;
                        events.Add(segments switch
                        {
                            [ImageSegment { Uri: "base64://live-card" }, TextSegment { Text: "📺 播放地址: " + WebUrl }] => "card",
                            [VideoSegment { Uri: "file:///clip.mp4" }] => "video",
                            _ => throw new Exception("Unexpected live message: " + scenario),
                        });
                        return Task.FromResult(new SentMessage("sent"));
                    case "SendImageAsync" when scenario == "development":
                        if (args[1] is not ImageSegment { Uri: "base64://live-card" })
                            throw new Exception("Development mode did not send the live preview card.");
                        events.Add("card");
                        return Task.FromResult(new SentMessage("sent"));
                    case "DownloadLiveReplayClipAsync":
                        var request = (ProviderLiveReplayClipDownloadRequest)args[1]!;
                        var stream = request.Streams.OrderBy(request.StreamRank).First();
                        if (request.MediaId != RoomId || request.PlatformId != "douyin" || request.Streams.Count != 2
                            || stream.Url != BestStream || stream.Protocol != "http_hls" || stream.Format != "ts")
                            throw new Exception("Incorrect replay sources: " + scenario);
                        events.Add("download");
                        return Task.FromResult(new ProviderLiveReplayClipDownloadResult("file:///clip.mp4", "/clip.mp4", stream, 8, 8, 32, "clip.m3u8"));
                    case "BuildLocalVideoSegmentAsync":
                        var clip = (ProviderLocalVideoSegmentRequest)args[1]!;
                        return Task.FromResult(new ProviderLocalVideoSegmentResult(new VideoSegment(clip.FileUri!), "file", clip.FileUri!, 1000, false));
                    default: throw new Exception($"Unexpected live operation {method}: {args.OfType<Exception>().FirstOrDefault()}");
                }
            });
            var renderer = module.CreateMediaCardRenderer(new ProviderCardRenderContext(null!, config, host));
            var context = new ProviderMessageHandlerContext(null!, config, provider, host, renderer) { Module = module };
            var type = typeof(DouyinParser).Assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
            using var handler = (IProviderMessageHandler)Activator.CreateInstance(type, context)!;
            await handler.ParseAndReplyAsync(new MessageEvent
            {
                Platform = "qq", MessageId = "source", Channel = Channel.Group("group"), Sender = new User("user"), Segments = [],
            }, url);
            string[] expected = scenario is "web" or "short" ? ["card", "download", "video"] : ["card"];
            if (!events.SequenceEqual(expected)) throw new Exception($"{scenario}: {string.Join(",", events)}");
        }
        Console.WriteLine("Douyin live: web and mobile room links, replay ordering, offline, unavailable streams and disabled replay passed.");
    }

    private sealed class LiveHandler(string scenario) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "v.douyin.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(ShareUrl) } });
            var room = new
            {
                id_str = RoomId, status = scenario == "offline" ? 4 : 2, title = "直播测试", user_count_str = "35",
                owner = new { nickname = "主播甲", web_rid = "123456" },
                stream_url = scenario == "no-stream" ? null : new
                {
                    hls_pull_url_map = new { SD1 = "https://cdn.example.com/sd/index.m3u8", FULL_HD1 = BestStream },
                    hls_pull_url = BestStream, flv_pull_url = new { HD1 = "https://cdn.example.com/live.flv" },
                },
            };
            if (request.RequestUri.AbsoluteUri == WebUrl)
            {
                var state = JsonSerializer.Serialize(new { roomStore = new { roomInfo = new { room, web_rid = "123456" } } });
                static string Chunk(string text) => $"<script>self.__pace_f.push([1,{JsonSerializer.Serialize(text)}])</script>";
                return Respond(Chunk("{\"roomInfo\":{}}\n") + Chunk(state[..40]) + Chunk(state[40..]));
            }
            if (request.RequestUri.AbsolutePath != "/webcast/room/reflow/info/" || !request.RequestUri.Query.Contains("room_id=" + RoomId))
                throw new Exception("Unexpected live request: " + request.RequestUri.AbsolutePath);
            return Respond(scenario == "web" ? "{}" : JsonSerializer.Serialize(new { status_code = 0, data = new { room } }));
        }

        private static Task<HttpResponseMessage> Respond(string content) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
    }
}
