using System.Reflection;
using System.Net;
using MyParser.Provider.BiliBili.Models;
using MyParser.Provider.BiliBili.Services;
using ShiroBot.Model.QQ;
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

        capture.Errors.Clear();
        capture.Warnings.Clear();
        using (BotLog.BeginScope(log))
        {
            await ReportProvider(ChannelType.Group, "Bilibili", ProviderFailureKind.Parse, new InvalidOperationException(
                "请求失败", new HttpRequestException(HttpRequestError.NameResolutionError, "无法解析上游域名")));
            await ReportProvider(ChannelType.Group, "Bilibili", ProviderFailureKind.Unexpected, new NullReferenceException("插件状态为空"));
            RequireLog(capture.Errors[0], "原因：DNS 无法解析目标域名 [reason=network_dns]", "http_error=NameResolutionError", "无法解析上游域名");
            RequireLog(capture.Errors[1], "原因：插件内部发生异常 [reason=plugin_error]", "NullReferenceException", "插件状态为空");

            await VerifyVideoDeliveryAsync(capture, services, rejectVideo: true, new QPermissionDeniedException("upload_group_file", 403, "机器人没有上传权限"));
            RequireLog(capture.Warnings.Single(), "reason=adapter_rejected", "operation=video_message", "视频编码不受支持");
            RequireLog(capture.Errors[2], "attempt=fallback", "原因：QQ 平台拒绝操作，权限不足 [reason=platform_permission_denied]",
                "platform_code=403", "机器人没有上传权限");
            RequireLog(capture.Errors[3], "delivery_stage=Send", "fallback_upload_failed=true");

            await VerifyVideoDeliveryAsync(capture, services, rejectVideo: false,
                new HttpRequestException("上传网关暂不可用", null, HttpStatusCode.BadGateway));
            RequireLog(capture.Errors[4], "delivery_stage=Upload", "原因：服务端返回错误（HTTP 502） [reason=http_server_error]",
                "http_status=502", "上传网关暂不可用");

            await VerifyVideoDeliveryAsync(capture, services, rejectVideo: false, uploadError: null, noMessageId: true);
            RequireLog(capture.Warnings[^1], "delivery_stage=Unconfirmed", "reason=delivery_unconfirmed", "operation=video_message");

            await VerifyVideoDeliveryAsync(capture, services, rejectVideo: false, uploadError: null,
                sendError: new InvalidOperationException("adapter wrapper", new TimeoutException("未收到视频送达回执")));
            RequireLog(capture.Warnings[^1], "delivery_stage=Unconfirmed", "reason=timeout", "未收到视频送达回执");

            await VerifyVideoDeliveryAsync(capture, services, rejectVideo: false, uploadError: null,
                sendError: new HttpRequestException("Gateway lost the send receipt", null, HttpStatusCode.GatewayTimeout), liveReplay: true);
            RequireLog(capture.Warnings[^1], "delivery_stage=Unconfirmed", "reason=http_timeout", "http_status=504");
            await VerifyVideoDeliveryAsync(capture, services, rejectVideo: false, uploadError: null, sendConfirmed: true);

            await VerifyVideoDeliveryAsync(capture, services, rejectVideo: true, uploadError: null,
                uploadReceipt: "group FileId=internal-file-id Mode=file elapsed=00:01");

            config.SendProviderFailureMessages = true;
            config.SendProviderFailureCards = true;
            config.FileProtocol = -1;
            await ReportProvider(ChannelType.Direct, "Bilibili", ProviderFailureKind.Parse, reason: "上游返回空数据");
            RequireLog(capture.Warnings[^1], "改发文字", "stage=status_card_render", "exception=");
            if (capture.Replies.Count != 3 || !capture.Replies[^1].Contains("解析", StringComparison.Ordinal))
                throw new Exception("A failed status card must fall back to one user-facing text notice.");
            if (capture.Replies[^1].Contains("上游返回空数据", StringComparison.Ordinal))
                throw new Exception("Internal failure details must stay in the logs.");

            config.QuoteReply = true;
            await ReportProvider(ChannelType.Group, "Bilibili", ProviderFailureKind.MediaDelivery,
                (Exception)Activator.CreateInstance(Service("MediaDeliveryFailure"),
                    [Enum.Parse(Service("MediaDeliveryStage"), "Send"), new QPermissionDeniedException("send_video", 403, "private-video-path.mp4"), false])!);
            var publicText = capture.Replies[^1];
            var diagnosticId = publicText.Split("排查编号：").Last();
            if (diagnosticId.Length != 12 || !publicText.Contains("权限不足", StringComparison.Ordinal)
                || publicText.Contains("private-video-path.mp4", StringComparison.Ordinal)
                || publicText.Contains("Bilibili", StringComparison.Ordinal))
                throw new Exception("A public failure must include a safe reason and a diagnostic ID.");
            RequireLog(capture.Errors[^1], $"diagnostic_id={diagnosticId}", "platform_code=403", "operation=send_video", "private-video-path.mp4");

            config.QuoteReply = false;
            capture.TextResult = new SentMessage("") { IsSuccess = false, ErrorMessage = "会话不允许发送文字" };
            await ReportProvider(ChannelType.Direct, "Bilibili", ProviderFailureKind.Parse, reason: "上游返回空数据");
            RequireLog(capture.Errors[^1], "stage=status_text", "reason=adapter_rejected", "会话不允许发送文字");
        }
        await VerifyFileMessageReceiptAsync();
        Console.WriteLine("Failure notifications and diagnostics verified: network, plugin, video delivery and file upload.");

        Task Report(ChannelType type) => ReportProvider(type, "抖音", ProviderFailureKind.MediaDelivery, (Exception)error);

        Task ReportProvider(ChannelType type, string provider, ProviderFailureKind kind, Exception? exception = null, string? reason = null)
            => services.ReportFailureAsync(config, new MessageEvent
            {
                Platform = "qq", InstanceId = "one", SelfId = "bot", MessageId = "source",
                Channel = new Channel("test", type), Sender = new User("user"), Segments = [],
            }, provider, kind, exception, reason);
    }

    private static void RequireLog(string log, params string[] details)
    {
        if (details.Any(detail => !log.Contains(detail, StringComparison.Ordinal)))
            throw new Exception($"Failure log missing details: {string.Join(", ", details)}. Actual: {log}");
    }

    private static async Task VerifyVideoDeliveryAsync(FailureNotificationContext capture, IProviderHostServices reporter,
        bool rejectVideo, Exception? uploadError, bool noMessageId = false, Exception? sendError = null,
        string? uploadReceipt = null, bool liveReplay = false, bool sendConfirmed = false)
    {
        const string fileUri = "file:///video.mp4";
        var uploadAttempts = 0;
        var failureReports = 0;
        var failureReactions = 0;
        var notices = new List<string>();
        var config = new PluginConfig
        {
            SendProviderFailureMessages = false,
            UploadVideoAsFile = true,
            UploadVideoAsFileOnlyOnVideoSendFailure = rejectVideo || sendConfirmed,
        };
        var services = SoundReplyProxy.Create<IProviderHostServices>((method, args) => method switch
        {
            "BuildLocalVideoSegmentAsync" => Task.FromResult(new ProviderLocalVideoSegmentResult(new VideoSegment(fileUri), "file", fileUri, 123, false)),
            "DownloadLiveReplayClipAsync" => Task.FromResult(new ProviderLiveReplayClipDownloadResult(fileUri, "video.mp4",
                ((ProviderLiveReplayClipDownloadRequest)args[1]!).Streams[0], 1, 1, 30, "clip.m3u8")),
            "SendSegmentsAsync" when sendError is not null => Task.FromException<SentMessage>(sendError),
            "SendSegmentsAsync" => Task.FromResult(rejectVideo
                ? new SentMessage("") { IsSuccess = false, ErrorMessage = "视频编码不受支持" }
                : new SentMessage(noMessageId ? "" : "video")),
            "UploadLocalVideoFileAsync" => Upload(),
            "ReplyTextAsync" => Reply((string)args[2]!),
            "ReactAsync" => React((string)args[1]!),
            "ReportFailureAsync" => Report(args),
            _ => throw new InvalidOperationException(method),
        });
        var context = new ProviderMessageHandlerContext(null!, config, null!, services, null);
        var assembly = typeof(MyParserPlugin).Assembly;
        Type HandlerType(string name) => assembly.GetType($"Shirobot.Plugin.MyParser.MessageHandling.{name}", true)!;
        using var replies = (IDisposable)Activator.CreateInstance(HandlerType("ReplyDownloadSubscriptions"))!;
        var deliveryContext = Activator.CreateInstance(HandlerType("MediaDeliveryContext"), [context, "Bilibili", replies])!;
        var videoDelivery = HandlerType("VideoDelivery");
        var delivery = Activator.CreateInstance(videoDelivery, [context, deliveryContext])!;
        var message = new MessageEvent
        {
            Platform = "qq", MessageId = "source", Channel = Channel.Group("group"), Sender = new User("user"), Segments = [],
        };
        var media = new ParsedMedia { ProviderId = "bilibili", ProviderName = "Bilibili", MediaId = "test", Kind = ParsedMediaKind.Video };
        var delivered = liveReplay
            ? await (Task<bool>)videoDelivery.GetMethod("SendLiveInfoAsync")!.Invoke(delivery,
                [message, media with { Kind = ParsedMediaKind.Live, Assets = [new() { Kind = MediaAssetKind.LiveStream, Url = "https://example.test/live" }] },
                    (Func<ProviderLiveReplayStream, int>)(_ => 0), CancellationToken.None])!
            : await (Task<bool>)videoDelivery.GetMethod("SendVideoAsync")!.Invoke(
                delivery, [message, media, CancellationToken.None, Task.FromResult((fileUri, "video.mp4"))])!;
        var unconfirmed = noMessageId || sendError is not null;
        var expectedFailures = unconfirmed || sendConfirmed || uploadReceipt is not null ? 0 : 1;
        if (delivered != (sendConfirmed || uploadReceipt is not null) || uploadAttempts != (unconfirmed || sendConfirmed ? 0 : 1)
            || failureReports != expectedFailures || failureReactions != expectedFailures)
            throw new Exception($"Unexpected delivery result: delivered={delivered}, upload attempts={uploadAttempts}, reports={failureReports}, reactions={failureReactions}.");
        if (uploadReceipt is not null)
        {
            var notice = notices.Single();
            if (!notice.Contains("文件上传", StringComparison.Ordinal)
                || notice.Contains("FileId", StringComparison.Ordinal)
                || notice.Contains("internal-file-id", StringComparison.Ordinal))
                throw new Exception("Group fallback notices must not expose internal upload receipts.");
        }

        Task<string> Upload()
        {
            uploadAttempts++;
            return uploadReceipt is not null ? Task.FromResult(uploadReceipt)
                : Task.FromException<string>(uploadError ?? new InvalidOperationException("Unexpected upload"));
        }

        Task<SentMessage> Reply(string text)
        {
            notices.Add(text);
            return Task.FromResult(new SentMessage("notice"));
        }

        Task React(string code)
        {
            if (code == "9") failureReactions++;
            return Task.CompletedTask;
        }

        Task Report(object?[] args)
        {
            failureReports++;
            return reporter.ReportFailureAsync((PluginConfig)args[0]!, (MessageEvent)args[1]!, (string)args[2]!,
                (ProviderFailureKind)args[3]!, (Exception?)args[4], (string?)args[5]);
        }
    }

    private static async Task VerifyFileMessageReceiptAsync()
    {
        var outcome = new SentMessage("") { IsSuccess = false, ErrorMessage = "文件大小超过平台限制" };
        var messages = SoundReplyProxy.Create<IMessageContext>((method, _) => method switch
        {
            "GetMessageCapabilities" => new MessageCapabilities { NativeFeatures = MessageFeatures.File },
            "ReplyAsync" => Task.FromResult(outcome),
            _ => throw new InvalidOperationException(method),
        });
        var bot = SoundReplyProxy.Create<IBotContext>((method, _) => method switch
        {
            "get_Message" => messages,
            "GetAdapterExtension" => null,
            _ => throw new InvalidOperationException(method),
        });
        var config = new PluginConfig();
        var type = typeof(MyParserPlugin).Assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!;
        var services = (IProviderHostServices)Activator.CreateInstance(type, [bot, config])!;
        using var lifetime = (IDisposable)services;
        var message = new MessageEvent
        {
            Platform = "qq", InstanceId = "test", MessageId = "source", Channel = Channel.Group("group"), Sender = new User("user"),
            Segments = [],
        };
        var file = Path.GetTempFileName();
        try
        {
            await ExpectFailureAsync("文件大小超过平台限制");

            var receipt = new FileUploadResult { FileId = "file-1", IsPublished = false };
            outcome = new SentMessage("") { UploadedFile = receipt };
            await ExpectFailureAsync("未确认文件发布到会话");

            outcome = outcome with { UploadedFile = receipt with { IsPublished = true } };
            RequireLog(await UploadAsync(), "FileId=file-1");
        }
        finally
        {
            File.Delete(file);
        }

        Task<string> UploadAsync() => services.UploadLocalVideoFileAsync(config, message, file, "Bilibili", "test");

        async Task ExpectFailureAsync(string detail)
        {
            try { await UploadAsync(); }
            catch (Exception ex) when (ex.Message.Contains(detail, StringComparison.Ordinal)) { return; }
            throw new Exception($"Upload must report: {detail}");
        }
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
    public SentMessage TextResult { get; set; } = new("notice");

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "get_Message")
        {
            var messages = DispatchProxy.Create<IMessageContext, FailureNotificationMessages>();
            var capture = (FailureNotificationMessages)messages;
            capture.Replies = Replies;
            capture.TextResult = TextResult;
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
    public SentMessage TextResult { get; set; } = new("notice");

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "ReplyAsync" && args![1] is IReadOnlyList<MessageSegment> segments
            && segments is [TextSegment { Text: var text }])
        {
            Replies.Add(text);
            return Task.FromResult(TextResult);
        }
        throw new InvalidOperationException("Unexpected message call: " + method.Name);
    }
}
