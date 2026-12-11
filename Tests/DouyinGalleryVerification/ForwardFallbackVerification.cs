using System.Reflection;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;

internal static class ForwardFallbackVerification
{
    private static readonly Assembly Plugin = typeof(MyParser.Provider.Douyin.Parsing.DouyinParser).Assembly;

    public static async Task RunAsync()
    {
        // 1. QQ + Raw：一条合并转发。
        var (level, host, messages) = await SendAsync("qq", new MessageCapabilities { NativeFeatures = MessageFeatures.Raw | MessageFeatures.Image }, images: 3);
        Check(level == "Forward" && host.Segments is [[RawSegment { Payload: QOutgoingForward }]], "QQ did not use the merged forward.");

        var album = new MessageCapabilities { NativeFeatures = MessageFeatures.Image | MessageFeatures.Text, MaxMediaSegments = 10 };
        (level, host, messages) = await SendAsync("telegram", album, images: 10);
        Check(level == "MediaGroups" && host.Segments is [var group] && group.OfType<ImageSegment>().Count() == 10
            && group[0] is TextSegment, "The album did not fit in one message.");
        (level, host, messages) = await SendAsync("telegram", album, images: 12, replyOnDemand: false);
        Check(level == "Nothing" && host.Segments.Count == 0, "An oversized album was split into multiple messages.");

        // 3. 只能一条一张图：发一张长图。
        (level, host, messages) = await SendAsync("discord", new MessageCapabilities { NativeFeatures = MessageFeatures.Image, MaxMediaSegments = 1 }, images: 3, longImage: true);
        Check(level == "LongImage" && host.ImagesSent == 1 && host.Segments.Count == 0 && messages.Subscriptions.Count == 0, "Single-media platform did not get one long image.");

        // 原图回复也必须整组发送。
        (level, host, messages) = await SendAsync("discord", new MessageCapabilities { NativeFeatures = MessageFeatures.Image, MaxMediaSegments = 1 }, images: 3, longImage: false);
        Check(level == "OnReply" && host.Segments.Count == 1 && host.Segments[0][0] is TextSegment && messages.Subscriptions.Count == 1,
            "Missing long image did not fall back to reply-on-demand.");
        await messages.Subscriptions[0](Reply("好看"));
        Check(host.Segments.Count == 1, "Unrelated reply triggered the content.");
        await messages.Subscriptions[0](Reply("原图"));
        Check(host.Segments is [[TextSegment], [TextSegment]], "An originals reply split the content into a series of messages.");
        messages.Capabilities = album;
        await messages.Subscriptions[0](Reply("原图"));
        Check(host.Segments.Count == 3 && host.Segments[^1].OfType<ImageSegment>().Count() == 3,
            "The originals did not use a single album after the adapter advertised support.");

        (level, host, messages) = await SendAsync("discord", new MessageCapabilities { NativeFeatures = MessageFeatures.Image, MaxMediaSegments = 1 }, images: 3, longImage: false, replyOnDemand: false);
        Check(level == "Nothing" && host.Segments.Count == 0 && messages.Subscriptions.Count == 0,
            "A failed gallery fell back to separate sends.");

        await VerifyArticlePagesAsync(hasNativeQqMessages: true, rejectForward: false, [true]);
        await VerifyArticlePagesAsync(hasNativeQqMessages: false, rejectForward: false, [false]);
        await VerifyArticlePagesAsync(hasNativeQqMessages: true, rejectForward: true, [true, false]);
        await VerifyArticlePagesAsync(hasNativeQqMessages: true, rejectForward: false, [true], unconfirmed: true);

        Console.WriteLine("Forward fallback passed: single albums, bounded previews, and no one-by-one sends after a failure or an originals reply.");
        Console.WriteLine("Article pages: QQ group forward and single bounded card on unsupported or rejected forwarding verified.");
    }

    private static async Task VerifyArticlePagesAsync(bool hasNativeQqMessages, bool rejectForward, bool[] expectedRenderModes, bool unconfirmed = false)
    {
        var host = DispatchProxy.Create<IProviderHostServices, FallbackHost>();
        var recorder = (FallbackHost)host;
        recorder.RejectForward = rejectForward;
        recorder.UnconfirmedForward = unconfirmed;
        var messages = DispatchProxy.Create<IMessageContext, FallbackMessages>();
        var subscriptions = Activator.CreateInstance(Plugin.GetType("Shirobot.Plugin.MyParser.MessageHandling.ReplyDownloadSubscriptions", true)!, true)!;
        var senderType = Plugin.GetType("Shirobot.Plugin.MyParser.MessageHandling.ForwardFallbackSender", true)!;
        var sender = Activator.CreateInstance(senderType, [messages, host, subscriptions, (Func<bool>)(() => hasNativeQqMessages)])!;
        var renderModes = new List<bool>();
        Task<IReadOnlyList<string>> RenderAsync(bool paginate, CancellationToken _)
        {
            renderModes.Add(paginate);
            return Task.FromResult<IReadOnlyList<string>>(paginate ? ["page1", "page2"] : ["bounded"]);
        }

        try
        {
            await (Task)senderType.GetMethod("SendArticleImagesAsync")!.Invoke(sender,
                [Message("qq"), (Func<bool, CancellationToken, Task<IReadOnlyList<string>>>)RenderAsync, "文章", "id", CancellationToken.None])!;
            Check(!unconfirmed, "An unconfirmed forward was reported as delivered.");
        }
        catch (Exception ex) when (unconfirmed && ex is IProviderClassifiedException { FailureKind: ProviderFailureKind.MediaDelivery })
        {
            Check(recorder.Segments.Count == 1 && recorder.ImagesSent == 0, "An unconfirmed forward triggered another send.");
        }
        Check(renderModes.SequenceEqual(expectedRenderModes), "Rendering did not match the group forwarding capability.");
        if (hasNativeQqMessages)
        {
            Check(recorder.Segments is [[RawSegment { Payload: QOutgoingForward { Messages: [
                { UserId: "bot", Segments: [QOutgoingImage { Uri: "page1" }] },
                { UserId: "bot", Segments: [QOutgoingImage { Uri: "page2" }] },
            ] } }]], "Article pages were not sent in order in one forward.");
        }
        else
        {
            Check(recorder.Segments.Count == 0, "A group without forwarding support attempted to send a forward.");
        }
        Check(recorder.ImageUris.SequenceEqual(!hasNativeQqMessages || rejectForward ? ["bounded"] : Array.Empty<string>()),
            "The article was split into multiple ordinary image messages.");
    }

    private static async Task<(string Level, FallbackHost Host, FallbackMessages Messages)> SendAsync(
        string platform, MessageCapabilities capabilities, int images, bool longImage = false, bool replyOnDemand = true)
    {
        var host = DispatchProxy.Create<IProviderHostServices, FallbackHost>();
        var messages = DispatchProxy.Create<IMessageContext, FallbackMessages>();
        ((FallbackMessages)messages).Capabilities = capabilities;
        var subscriptions = Activator.CreateInstance(Plugin.GetType("Shirobot.Plugin.MyParser.MessageHandling.ReplyDownloadSubscriptions", true)!, true)!;
        var senderType = Plugin.GetType("Shirobot.Plugin.MyParser.MessageHandling.ForwardFallbackSender", true)!;
        var sender = Activator.CreateInstance(senderType, [messages, host, subscriptions, (Func<bool>)(() => false)])!;

        var nodeType = Plugin.GetType("Shirobot.Plugin.MyParser.Sdk.OutgoingForwardedMessage", true)!;
        var nodes = Array.CreateInstance(nodeType, images + 1);
        nodes.SetValue(Activator.CreateInstance(nodeType, ["u", "作者", (IReadOnlyList<MessageSegment>)[new TextSegment("正文")]]), 0);
        for (var i = 0; i < images; i++)
            nodes.SetValue(Activator.CreateInstance(nodeType, ["u", "作者", (IReadOnlyList<MessageSegment>)[new ImageSegment($"base64://{i}")]]), i + 1);
        var packageType = Plugin.GetType("Shirobot.Plugin.MyParser.MessageHandling.ForwardPackage", true)!;
        var package = Activator.CreateInstance(packageType, [nodes, "测试"])!;
        if (longImage)
            packageType.GetProperty("RenderLongImagesAsync")!.SetValue(package,
                new Func<bool, CancellationToken, Task<IReadOnlyList<string>>>((_, _) =>
                    Task.FromResult<IReadOnlyList<string>>(["base64://long"])));
        packageType.GetProperty("ReplyOnDemand")!.SetValue(package, replyOnDemand);
        var task = (Task)senderType.GetMethod("SendAsync")!.Invoke(sender, [Message(platform), package, CancellationToken.None])!;
        await task;
        var level = task.GetType().GetProperty("Result")!.GetValue(task)!.ToString()!;
        return (level, (FallbackHost)(object)host, (FallbackMessages)(object)messages);
    }

    private static MessageEvent Message(string platform) => new()
    {
        Platform = platform, InstanceId = "one", SelfId = "bot", MessageId = "source",
        Channel = new Channel("g", ChannelType.Group), Sender = new User("user"), Segments = [],
    };

    private static MessageEvent Reply(string text) => Message("discord") with { MessageId = "reply", Segments = [new TextSegment(text)] };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

public class FallbackHost : DispatchProxy
{
    public List<IReadOnlyList<MessageSegment>> Segments { get; } = [];
    public List<string> ImageUris { get; } = [];
    public int ImagesSent => ImageUris.Count;
    public bool RejectForward { get; set; }
    public bool UnconfirmedForward { get; set; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "SendSegmentsAsync":
                var segments = (IReadOnlyList<MessageSegment>)args![1]!;
                Segments.Add(segments);
                if (UnconfirmedForward && segments is [RawSegment { Payload: QOutgoingForward }])
                    return Task.FromResult(new SentMessage("") { IsSuccess = true });
                return Task.FromResult(RejectForward && segments is [RawSegment { Payload: QOutgoingForward }]
                    ? new SentMessage("") { IsSuccess = false }
                    : new SentMessage("m" + Segments.Count));
            case "SendImageAsync":
                ImageUris.Add(((ImageSegment)args![1]!).Uri);
                return Task.FromResult(new SentMessage("long"));
            case "DecodeBase64ImageForRender" or "DecodeImageFileForRender": return null;
            default: throw new InvalidOperationException("Unexpected host call: " + method.Name);
        }
    }
}

public class FallbackMessages : DispatchProxy
{
    public MessageCapabilities Capabilities { get; set; } = new();
    public List<ReplyMessageHandler> Subscriptions { get; } = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "GetMessageCapabilities": return Capabilities;
            case "SubscribeReply":
                Subscriptions.Add((ReplyMessageHandler)args![2]!);
                return DispatchProxy.Create<IReplySubscription, NoopSubscription>();
            default: throw new InvalidOperationException("Unexpected message call: " + method.Name);
        }
    }
}

public class NoopSubscription : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => null;
}
