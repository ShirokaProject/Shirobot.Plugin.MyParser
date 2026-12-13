using System.Reflection;
using MyParser.Provider.BiliBili.Models;
using MyParser.Provider.BiliBili.Services;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Parsing;

internal static class FailureNotificationVerification
{
    public static async Task RunAsync()
    {
        var config = new PluginConfig();
        if (!config.SendProviderFailureMessagesToGroups || !config.SendProviderFailureCards)
            throw new Exception("Group errors and failure cards must be enabled by default.");

        var context = DispatchProxy.Create<IBotContext, FailureNotificationContext>();
        var capture = (FailureNotificationContext)context;
        var assembly = typeof(MyParserPlugin).Assembly;
        Type Service(string name) => assembly.GetType($"Shirobot.Plugin.MyParser.Services.{name}", true)!;
        using var host = (IDisposable)Activator.CreateInstance(
            assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!, [context, config])!;
        var services = (IProviderHostServices)host;
        var stage = Enum.Parse(Service("MediaDeliveryStage"), "Prepare");
        var error = Activator.CreateInstance(Service("MediaDeliveryFailure"), [stage, new InvalidDataException(), false])!;

        config.SendProviderFailureMessagesToGroups = false;
        await Report(ChannelType.Group);
        await Report(ChannelType.Thread);
        if (capture.Replies.Count != 0) throw new Exception("Group and thread error notices were not suppressed.");

        config.SendProviderFailureCards = false;
        await Report(ChannelType.Direct);
        config.SendProviderFailureMessagesToGroups = true;
        await Report(ChannelType.Group);
        if (capture.Replies.Count != 2 || capture.Replies.Any(text => !text.Contains("MEDIA-PREPARE", StringComparison.Ordinal)))
            throw new Exception("Text notices must preserve the media diagnostic code.");

        config.SendProviderFailureMessages = false;
        await Report(ChannelType.Direct);
        await Report(ChannelType.Group);
        if (capture.Replies.Count != 2) throw new Exception("The global switch must silence all notices.");

        var log = SoundReplyProxy.Create<IConsoleLogger>((method, args) =>
        {
            if (method == "Error") capture.Errors.Add((string)args[0]!);
            if (method == "Warning") capture.Warnings.Add((string)args[0]!);
            return null;
        });
        using (BotLog.BeginScope(log))
        {
            await ReportProvider(ChannelType.Group, "Bilibili", ProviderFailureKind.Parse,
                new BilibiliParseException("B站直播接口错误 -352: -352"));
            await ReportProvider(ChannelType.Direct, "网易云音乐", ProviderFailureKind.Parse, reason: "未取得可用音频");
            await ReportProvider(ChannelType.Group, "抖音", ProviderFailureKind.MediaDelivery,
                new InvalidOperationException("投递失败", new IOException("连接中断")));
            using var http = new HttpClient(new LiveApiStub());
            var live = await new BilibiliLiveParser(http).ParseAsync("https://live.bilibili.com/123456");
            if (live.Title != "直播标题" || live.AnchorName != "主播" || live.LiveStatus != 1
                || live.CoverUrl != "https://example.test/cover.png" || live.Streams.Count != 1
                || live.RoomAudienceCount != 1638 || live.GuardCount != 398
                || capture.Warnings.Count != 1 || !capture.Warnings[0].Contains("B站直播接口错误 -352", StringComparison.Ordinal))
                throw new Exception("The live APIs must supply cover, anchor, counts and playback without the old endpoint or HTML.");
            using var missingCountsHttp = new HttpClient(new LiveApiStub(missingCounts: true));
            var missingCounts = await new BilibiliLiveParser(missingCountsHttp).ParseAsync("https://live.bilibili.com/123456");
            if (missingCounts.RoomAudienceCount is not null || missingCounts.GuardCount != 0)
                throw new Exception("Missing audience counts must remain distinct from an actual zero guard count.");
            var renderer = assembly.GetType("MyParser.Provider.BiliBili.BilibiliMediaCardRenderer", true)!;
            var makeCard = renderer.GetMethod("CreateLiveViewModel", BindingFlags.NonPublic | BindingFlags.Static)!;
            using var cardHttp = new HttpClient(new LiveApiStub());
            var provider = new MyParser.Provider.BiliBili.Parsing.BilibiliLiveParseProvider(new BilibiliLiveParser(cardHttp));
            var media = await provider.ParseAsync("https://live.bilibili.com/123456");
            var card = (MediaCardViewModel)makeCard.Invoke(null, [media, null, null, null])!;
            if (!card.Metrics.Select(metric => metric.Label).SequenceEqual(["房间观众", "大航海", "已播"]))
                throw new Exception("Live cards must show audience, guards and duration in that order.");
            var missingCard = (MediaCardViewModel)makeCard.Invoke(null, [media with
            {
                Attributes = new Dictionary<string, string> { ["live_status"] = "1", ["guard_count"] = "0" },
            }, null, null, null])!;
            if (missingCard.Metrics.Count != 1 || missingCard.Metrics[0] is not { Label: "大航海", Value: "0" })
                throw new Exception("Live cards must omit unavailable metrics but show genuine zero counts.");
            await VerifyLiveCardLinkAsync(assembly, provider, media);
            using var failingHttp = new HttpClient(new LiveApiStub(failRoomInfo: true));
            try
            {
                await new BilibiliLiveParser(failingHttp).ParseAsync("https://live.bilibili.com/123456");
                throw new Exception("Room-info errors must not trigger a fallback request.");
            }
            catch (BilibiliParseException ex) when (ex.Message.Contains("-352", StringComparison.Ordinal)) { }
        }
        if (capture.Replies.Count != 2 || capture.Errors.Count != 3
            || !capture.Errors[0].Contains("BilibiliParseException: B站直播接口错误 -352", StringComparison.Ordinal)
            || !capture.Errors[1].Contains("context=未取得可用音频", StringComparison.Ordinal)
            || !capture.Errors[2].Contains("cause=System.IO.IOException: 连接中断", StringComparison.Ordinal))
            throw new Exception("Provider errors must reach BotLog with their cause even when chat notices are disabled.");
        Console.WriteLine("Failure notifications: card defaults, text diagnostics, suppression and BotLog errors verified.");

        Task Report(ChannelType type) => ReportProvider(type, "抖音", ProviderFailureKind.MediaDelivery, (Exception)error);

        Task ReportProvider(ChannelType type, string provider, ProviderFailureKind kind, Exception? exception = null, string? reason = null)
            => services.ReportFailureAsync(config, new MessageEvent
            {
                Platform = "qq", InstanceId = "one", SelfId = "bot", MessageId = "source",
                Channel = new Channel("test", type), Sender = new User("user"), Segments = [],
            }, provider, kind, exception, reason);
    }

    private static async Task VerifyLiveCardLinkAsync(Assembly assembly, IParseProvider provider, ParsedMedia media)
    {
        const string link = "📺 播放地址: https://live.bilibili.com/blackboard/activity-player-v3.html?cid=123456&danmaku=0&entrance=0&recommend=0";
        var matched = false;
        var host = SoundReplyProxy.Create<IProviderHostServices>((method, args) => method switch
        {
            "SendSegmentsAsync" => Send((IReadOnlyList<MessageSegment>)args[1]!),
            "ReactAsync" => Task.CompletedTask,
            _ => throw new InvalidOperationException(method),
        });
        var renderer = SoundReplyProxy.Create<IProviderMediaCardRenderer>((method, _) => method == "RenderAsync"
            ? Task.FromResult<string?>("https://example.test/card") : throw new InvalidOperationException(method));
        var type = assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
        var config = new PluginConfig { SendBilibiliLiveReplayClip = false };
        var handler = Activator.CreateInstance(type, new ProviderMessageHandlerContext(null!, config, provider, host, renderer)
        {
            Module = new MyParser.Provider.BiliBili.BilibiliProviderModule(),
        })!;
        var send = type.GetMethod("PresentAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var message = new MessageEvent
        {
            Platform = "qq", MessageId = "source", Channel = new Channel("test", ChannelType.Group), Sender = new User("user"), Segments = [],
        };
        await (Task)send.Invoke(handler, [message, media, false, CancellationToken.None])!;
        if (!matched)
            throw new Exception("The Bilibili live cover and its player link must be sent together.");

        Task<SentMessage> Send(IReadOnlyList<MessageSegment> segments)
        {
            matched = segments is [ImageSegment, TextSegment { Text: link }];
            return Task.FromResult(new SentMessage("live-card"));
        }
    }
}

public class FailureNotificationContext : DispatchProxy
{
    public List<string> Replies { get; } = [];
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "get_Message")
        {
            var messages = DispatchProxy.Create<IMessageContext, FailureNotificationMessages>();
            ((FailureNotificationMessages)messages).Replies = Replies;
            return messages;
        }
        throw new InvalidOperationException("Unexpected context call: " + method.Name);
    }
}

internal sealed class LiveApiStub(bool failRoomInfo = false, bool missingCounts = false) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var json = request.RequestUri!.AbsolutePath switch
        {
            "/room/v1/Room/room_init" => """{"code":0,"data":{"room_id":123456,"uid":42,"live_status":1,"live_time":1700000000}}""",
            "/room/v1/Room/get_info" when failRoomInfo => """{"code":-352,"message":"-352"}""",
            "/room/v1/Room/get_info" => """{"code":0,"data":{"title":"直播标题","user_cover":"https://example.test/cover.png"}}""",
            "/live_user/v1/UserInfo/get_anchor_in_room" => """{"code":0,"data":{"info":{"uname":"主播"}}}""",
            "/xlive/web-room/v2/index/getRoomPlayInfo" =>
                """{"code":0,"data":{"playurl_info":{"playurl":{"stream":[{"protocol_name":"http_hls","format":[{"format_name":"fmp4","codec":[{"codec_name":"avc","base_url":"/stream.m3u8","url_info":[{"host":"https://example.test"}]}]}]}]}}}}""",
            "/xlive/general-interface/v1/rank/getOnlineGoldRank" when missingCounts => """{"code":-352,"message":"-352"}""",
            "/xlive/general-interface/v1/rank/getOnlineGoldRank" => """{"code":0,"data":{"onlineNum":1638}}""",
            "/xlive/app-room/v2/guardTab/topList" when missingCounts => """{"code":0,"data":{"info":{"num":0}}}""",
            "/xlive/app-room/v2/guardTab/topList" => """{"code":0,"data":{"info":{"num":398}}}""",
            "/x/web-interface/card" => """{"code":-352,"message":"-352"}""",
            var path => throw new InvalidOperationException($"Unexpected live API request: {path}"),
        };
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}

public class FailureNotificationMessages : DispatchProxy
{
    public List<string> Replies { get; set; } = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "ReplyAsync" && args![1] is IReadOnlyList<MessageSegment> segments
            && segments is [TextSegment { Text: var text }])
        {
            Replies.Add(text);
            return Task.FromResult(new SentMessage("notice"));
        }
        throw new InvalidOperationException("Unexpected message call: " + method.Name);
    }
}
