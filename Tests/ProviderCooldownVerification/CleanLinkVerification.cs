using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class CleanLinkVerification
{
    private const string Bili = "https://www.bilibili.com/video/BV1c8U6zRE4p/";
    private const string Douyin = "https://www.iesdouyin.com/share/note/7715043720861027313/";

    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var server = ServeAsync(proxy, timeout.Token);
        var config = new PluginConfig
        {
            AutoParseBilibiliLinks = false, AutoParseDouyinLinks = false, MediaDownloadRetryCount = 0,
            BilibiliUseProxy = true, DouyinUseProxy = true,
            HttpProxy = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}",
        };

        var cleaner = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.Parsing.ShareLinkCleaner", true)!;
        var cleanText = cleaner.GetMethod("CleanTextAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        Task<string?> CleanAsync(string text) =>
            (Task<string?>)cleanText.Invoke(null, [text, config, timeout.Token])!;

        foreach (var (input, expected) in new (string, string?)[]
        {
            ($"【体素法详解】 {Bili}?share_source=copy_web&vd_source=abc&p=2&t=30。\r\n继续观看",
                $"【体素法详解】 {Bili}?p=2&t=30。\r\n继续观看"),
            ($"分享\n{Douyin}?share_token=abc&extra_params=tracking&future_tag=yes&is_slides=1",
                $"分享\n{Douyin}?is_slides=1"),
            ("https://youtu.be/AbCdEfGhIJK?si=abc&t=42", null),
            ("https://x.com/user/status/1?s=20&t=abc", null),
            ($"混合 {Bili}?vd_source=abc https://youtu.be/AbCdEfGhIJK?si=abc", null),
            ("https://music.163.com/#/song?id=1&uct2=abc", "https://music.163.com/#/song?id=1"),
            ("https://mp.weixin.qq.com/s?__biz=id&mid=1&idx=1&sn=abc&scene=21#wechat_redirect",
                "https://mp.weixin.qq.com/s?__biz=id&mid=1&idx=1&sn=abc#wechat_redirect"),
            ("https://www.bilibili.com/video/BV1c8U6zRE4p/?%75tm_source=a&id=%2b&ref=kept&kid=1&ID=2&fbclid=b#anchor",
                "https://www.bilibili.com/video/BV1c8U6zRE4p/?id=%2b&ref=kept&kid=1&ID=2#anchor"),
            ("https://www.bilibili.com/video/BV1c8U6zRE4p/?X-Amz-Signature=a&utm_source=covered",
                "https://www.bilibili.com/video/BV1c8U6zRE4p/?X-Amz-Signature=a&utm_source=covered"),
            ("https://example.com/post?id=1&gclid=abc", null),
            ("https://multimedia.nt.qq.com.cn/download?appid=1407&fileid=abc", null),
            ("https://gchat.qpic.cn/gchatpic_new/123/456/0", null),
            ("https://example.com:1000/post?id=1&gclid=abc", null),
            ("http://b23.tv/first", Bili.Replace("https:", "http:") + "?p=2"),
            ("http://v.douyin.com/note", Douyin + "?is_slides=1"),
            ("http://b23.tv/external", null),
        })
            Check(await CleanAsync(input) == expected, $"Unexpected cleaned share: {input}");

        var domains = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.Parsing.ShareLinkDomains", true)!;
        var extractSupported = domains.GetMethod("ExtractSupportedLink", BindingFlags.Static | BindingFlags.Public)!;
        foreach (var rejected in new[]
        {
            "https://multimedia.nt.qq.com.cn/download?appid=1407&fileid=abc",
            "https://gchat.qpic.cn/gchatpic_new/123/456/0",
            "https://example.com/post?id=1&gclid=abc",
            "https://www.bilibili.com/",
        })
            Check(extractSupported.Invoke(null, [rejected]) is null, $"Non-provider link must be rejected: {rejected}");
        Check(extractSupported.Invoke(null, ["https://music.163.com/#/song?id=1&uct2=abc"]) is string,
            "Hash-routed NetEase link must be accepted.");

        // Turning on only AutoParse without second confirmation must remain blocked.
        config.AutoParseYouTubeLinks = true;
        config.AutoParseXLinks = true;
        Check(await CleanAsync("https://youtu.be/AbCdEfGhIJK?si=abc&t=42") is null,
            "YouTube must stay blocked without ConfirmEnableYouTube.");
        Check(await CleanAsync("https://x.com/user/status/1?s=20&t=abc") is null,
            "X must stay blocked without ConfirmEnableX.");

        config.ConfirmEnableYouTube = true;
        config.ConfirmEnableX = true;
        Check(await CleanAsync("https://youtu.be/AbCdEfGhIJK?si=abc&t=42 https://x.com/user/status/1?s=20&t=abc")
            == "https://youtu.be/AbCdEfGhIJK?t=42 https://x.com/user/status/1",
            "Enabled and confirmed YouTube and X links must clean properly.");
        config.AutoParseYouTubeLinks = false;
        config.AutoParseXLinks = false;
        config.ConfirmEnableYouTube = false;
        config.ConfirmEnableX = false;

        var assembly = typeof(MyParserPlugin).Assembly;
        var managerType = assembly.GetType("Shirobot.Plugin.MyParser.ParseTaskManager", true)!;
        var manager = Activator.CreateInstance(managerType, [config])!;
        var host = DispatchProxy.Create<IProviderHostServices, CleanCommandHost>();
        var bot = DispatchProxy.Create<IBotContext, CleanCommandBot>();
        var messages = DispatchProxy.Create<IMessageContext, CleanCommandMessages>();
        ((CleanCommandBot)bot).Messages = messages;
        var catalogType = assembly.GetType("Shirobot.Plugin.MyParser.ProviderCatalog", true)!;
        using var catalog = (IDisposable)Activator.CreateInstance(catalogType, [bot, config, null])!;
        catalogType.GetMethod("DiscoverModules")!.Invoke(catalog, null);
        catalogType.GetMethod("CreateProviders")!.Invoke(catalog, null);
        var coordinatorType = assembly.GetType("Shirobot.Plugin.MyParser.MessageParseCoordinator", true)!;
        var coordinator = Activator.CreateInstance(coordinatorType, [bot, config, catalog, manager, host])!;
        var quoted = Message("original", new TextSegment("原文标题\n" + Bili + "?spm_id_from=abc\n原来的尾注"));
        ((CleanCommandMessages)messages).Quoted = quoted;
        try
        {
            await CheckCommandAsync(Message("inline", new TextSegment("#纯净 【标题】 " + Bili + "?vd_source=abc")),
                "【标题】 " + Bili);
            await CheckCommandAsync(Message("reply", new QuoteSegment(quoted.MessageId), new TextSegment("#纯净")),
                "原文标题\n" + Bili + "\n原来的尾注");
            await CheckCommandAsync(Message("blocked-x", new TextSegment("#纯净 https://x.com/user/status/1?s=20")),
                "解析已关闭: X 未启用或未完成二次确认。");
            await CheckCommandAsync(Message("blocked-yt", new TextSegment("#纯净 https://youtu.be/AbCdEfGhIJK?si=abc")),
                "解析已关闭: YouTube 未启用或未完成二次确认。");
            await CheckCommandAsync(Message("parse-blocked-x", new TextSegment("#解析 https://x.com/user/status/1")),
                "解析已关闭: X 未启用或未完成二次确认。");
            await CheckCommandAsync(Message("comment-blocked-yt", new TextSegment("#评论解析 https://youtu.be/AbCdEfGhIJK")),
                "解析已关闭: YouTube 未启用或未完成二次确认。");
        }
        finally
        {
            await (Task)managerType.GetMethod("StopAsync")!.Invoke(manager, null)!;
            await timeout.CancelAsync();
            await server;
        }
        // Direct egress guard in ProviderMessageSender must refuse disabled YouTube/X URLs.
        var senderType = assembly.GetType("Shirobot.Plugin.MyParser.Services.ProviderMessageSender", true)!;
        var uploadType = senderType.GetConstructors()[0].GetParameters()[1].ParameterType;
        var upload = Activator.CreateInstance(uploadType,
            [(Func<Uri, string?>)(_ => null), (Func<byte[], string, Task<string>>)((_, _) => Task.FromResult("")), config])!;
        var sender = Activator.CreateInstance(senderType, [bot, upload])!;
        senderType.GetProperty("Config", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .SetValue(sender, config);
        var blockedReply = await (Task<SentMessage>)senderType.GetMethod("ReplyTextAsync")!
            .Invoke(sender, [config, Message("egress-yt"), "https://youtu.be/AbCdEfGhIJK"])!;
        Check(!blockedReply.IsSuccess, "ProviderMessageSender.ReplyTextAsync must block disabled YouTube links.");
        var blockedSeg = await (Task<SentMessage>)senderType.GetMethod("SendSegmentsAsync")!
            .Invoke(sender, [Message("egress-x"), (IReadOnlyList<MessageSegment>)[new TextSegment("https://x.com/user/status/1")]])!;
        Check(!blockedSeg.IsSuccess, "ProviderMessageSender.SendSegmentsAsync must block disabled X links.");

        Console.WriteLine("Clean link verification passed: redirects, tracking rules, exact share format and quoted messages.");

        async Task CheckCommandAsync(MessageEvent message, string expected)
        {
            var hostFixture = (CleanCommandHost)host;
            hostFixture.Sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Check((bool)coordinatorType.GetMethod("ShouldAutoParse")!.Invoke(coordinator, [message])!,
                "Explicit command depended on auto-parse switches.");
            await (Task)coordinatorType.GetMethod("HandleAutoParseAsync")!.Invoke(coordinator, [message])!;
            Check(await hostFixture.Sent.Task.WaitAsync(timeout.Token) == expected, "Command changed share formatting.");
        }
    }

    private static MessageEvent Message(string id, params MessageSegment[] segments) => new()
    {
        InstanceId = "test", Platform = "qq-official", MessageId = id, Sender = new User("tester"),
        Channel = new Channel("group", ChannelType.Group), Segments = segments, Timestamp = DateTimeOffset.UtcNow,
    };

    private static async Task ServeAsync(TcpListener proxy, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await proxy.AcceptTcpClientAsync(token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                var line = await reader.ReadLineAsync(token) ?? throw new IOException("No proxy request.");
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                var uri = new Uri(line.Split(' ')[1]);
                var location = (uri.IdnHost, uri.AbsolutePath) switch
                {
                    ("b23.tv", "/first") => "/second",
                    ("b23.tv", "/second") => Bili.Replace("https:", "http:") + "?p=2&spm_id_from=redirect",
                    ("b23.tv", "/external") => "https://example.com/untrusted",
                    ("v.douyin.com", "/note") => Douyin + "?share_token=redirect&is_slides=1",
                    ("www.bilibili.com", _) => null,
                    _ => throw new InvalidOperationException("Unexpected redirect request: " + uri.GetLeftPart(UriPartial.Path))
                };
                var status = location is null ? "200 OK\r\n" : $"302 Found\r\nLocation: {location}\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}Content-Length: 0\r\nConnection: close\r\n\r\n"), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static void Check(bool passed, string reason)
    {
        if (!passed) throw new InvalidOperationException(reason);
    }
}

public class CleanCommandBot : DispatchProxy
{
    public IMessageContext Messages { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
    {
        "get_Message" => Messages,
        "GetAdapterExtension" => null,
        _ => throw new NotSupportedException(method?.Name),
    };
}

public class CleanCommandMessages : DispatchProxy
{
    public MessageEvent Quoted { get; set; } = null!;
    protected override object Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == "GetMessageAsync" && args?[0] is MessageReference reference && reference == Quoted.Reference
            ? Task.FromResult<MessageEvent?>(Quoted) : throw new NotSupportedException(method?.Name);
}

public class CleanCommandHost : DispatchProxy
{
    public TaskCompletionSource<string> Sent { get; set; } = null!;
    protected override object Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
    {
        "ReplyTextAsync" => Complete((string)args![2]!, new SentMessage("sent")),
        "ReplyNoticeAsync" => Complete($"{args![3]}: {args[4]}", Task.CompletedTask),
        _ => throw new NotSupportedException(method?.Name),
    };

    private object Complete<T>(string value, T result)
    {
        Sent.TrySetResult(value);
        return result is SentMessage sent ? Task.FromResult(sent) : (object)Task.CompletedTask;
    }
}
