using System.Reflection;
using System.Security.Cryptography;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class VideoDeliveryVerification
{
    private static readonly Assembly Plugin = typeof(MyParserPlugin).Assembly;
    private static Type PluginType(string name) => Plugin.GetType($"Shirobot.Plugin.MyParser.{name}", throwOnError: true)!;

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("myparser-video-delivery-");
        try
        {
            await Base64PreservesChunkBoundariesAsync(root.FullName);
            await ReplayStreamsOwnedFilesAsync(root.FullName);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task Base64PreservesChunkBoundariesAsync(string root)
    {
        using var host = CreateHost(null, new PluginConfig { FileProtocol = 0 });
        var services = (IProviderHostServices)host;
        var path = Path.Combine(root, "payload.bin");
        var bytes = new byte[4 * 1024 * 1024 + 2];
        new Random(71).NextBytes(bytes);
        foreach (var length in new[] { 0, 48 * 1024, 48 * 1024 + 1, 48 * 1024 + 2 })
        {
            File.WriteAllBytes(path, bytes.AsSpan(0, length));
            var uri = await services.BuildRecordUriAsync(path);
            Check(uri == "base64://" + Convert.ToBase64String(bytes.AsSpan(0, length)), $"Base64 changed at {length} bytes.");
        }

        File.WriteAllBytes(path, bytes);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var result = await services.BuildRecordUriAsync(path);
        var overhead = GC.GetTotalAllocatedBytes(precise: true) - before - result.Length * sizeof(char);
        Check(overhead < 1024 * 1024, $"File-to-Base64 allocated {overhead:N0} bytes beyond the result string.");
        Check(result == "base64://" + Convert.ToBase64String(bytes), "Large Base64 payload changed.");

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await services.BuildRecordUriAsync(path, canceled.Token);
            throw new InvalidOperationException("Canceled Base64 preparation returned a payload.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
        Console.WriteLine($"PASS Base64PreservesChunkBoundariesAsync: byte-identical, cancellation honored, {overhead:N0} bytes beyond the final string.");
    }

    private static async Task ReplayStreamsOwnedFilesAsync(string root)
    {
        var runtime = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", throwOnError: true)!;
        var factory = runtime.GetProperty("TemporaryDirectoryFactory")!;
        var previous = factory.GetValue(null);
        var owned = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
        factory.SetValue(null, (Func<TemporaryDirectory>)(() => new(owned, DateTimeOffset.UtcNow.AddMinutes(5))));
        try
        {
            var directory = (string)runtime.GetMethod("CreateTempDirectory")!.Invoke(null, null)!;
            var path = Path.Combine(directory, "replay.mp4");
            byte[] bytes = [0, 1, 127, 128, 255];
            File.WriteAllBytes(path, bytes);
            var expected = SHA256.HashData(bytes);
            var sends = 0;
            Stream? lastStream = null;
            var api = VideoDeliveryProbe.Create<IQOfficialMessageApi>((method, args) =>
            {
                Check(method.Name == "SendAsync" && args[0] is QOfficialMessageTarget { Scene: QOfficialMessageScene.Group, Id: "group" }
                    && args[2] is QOfficialMessageReply { MessageId: "source" }, "Official upload changed the target or reply.");
                Check(args[1] is QOfficialMediaSourceMessage { Type: QOfficialMediaType.Video, Content: FileStream, FileName: "video.mp4" },
                    "Official video upload must receive a file stream.");
                lastStream = ((QOfficialMediaSourceMessage)args[1]!).Content;
                Check(SHA256.HashData(lastStream).SequenceEqual(expected), "Official upload received different bytes.");
                sends++;
                return Task.FromResult("sent");
            });
            var messages = DispatchProxy.Create<IMessageContext, CardMessages>();
            var bot = VideoDeliveryProbe.Create<IBotContext>((method, _) => method.Name switch
            {
                "get_Message" => messages,
                "GetAdapterExtension" when method.GetGenericArguments()[0] == typeof(IQOfficialMessageApi) => api,
                _ => throw new InvalidOperationException(method.Name),
            });
            var config = new PluginConfig { SendCoverImages = false };
            using var lifetime = CreateHost(bot, config);
            var services = (IProviderHostServices)lifetime;
            var uri = new Uri(path).AbsoluteUri;
            var source = new MessageEvent { Platform = "qq-official", MessageId = "source", Channel = Channel.Group("group"), Sender = new User("user"), Segments = [] };
            const string playlist = "https://example.test/live.m3u8";
            var media = new ParsedMedia { ProviderId = "douyin", ProviderName = "抖音", MediaId = "replay", Kind = ParsedMediaKind.Live,
                Assets = [new MediaAsset { Kind = MediaAssetKind.LiveStream, Url = playlist }] };
            var clip = new ProviderLiveReplayClipDownloadResult(uri, path, new("http_hls", "ts", "avc", 1, 0, playlist), 1, 1, 4, "playlist.m3u8");
            var host = VideoDeliveryProbe.Create<IProviderHostServices>((method, args) => method.Name switch
            {
                "DownloadLiveReplayClipAsync" => Task.FromResult(clip),
                "BuildLocalVideoSegmentAsync" => services.BuildLocalVideoSegmentAsync(config,
                    (ProviderLocalVideoSegmentRequest)args[1]!, (CancellationToken)args[2]!),
                "SendSegmentsAsync" => services.SendSegmentsAsync((MessageEvent)args[0]!, (IReadOnlyList<MessageSegment>)args[1]!),
                "ReportFailureAsync" => throw new InvalidOperationException("Replay failed.", args.OfType<Exception>().Single()),
                _ => throw new InvalidOperationException(method.Name),
            });
            var handler = new ProviderMessageHandlerContext(bot, config, null!, host);
            using var replies = (IDisposable)Activator.CreateInstance(PluginType("MessageHandling.ReplyDownloadSubscriptions"))!;
            var context = Activator.CreateInstance(PluginType("MessageHandling.MediaDeliveryContext"), handler, "抖音", replies)!;
            var delivery = Activator.CreateInstance(PluginType("MessageHandling.VideoDelivery"), handler, context)!;
            foreach (var protocol in new[] { 0, 1, 2 })
            {
                config.FileProtocol = protocol;
                lastStream = null;
                var sent = (Task<bool>)delivery.GetType().GetMethod("SendLiveInfoAsync")!.Invoke(delivery,
                    [source, media, (Func<ProviderLiveReplayStream, int>)(_ => 0), CancellationToken.None])!;
                Check(await sent && sends == protocol + 1 && lastStream is { CanRead: false },
                    $"Protocol {protocol} failed to stream and close the replay.");
            }

            config.FileProtocol = 0;
            var thread = source with { Channel = new Channel("thread", ChannelType.Thread) };
            var fallback = (Task<bool>)delivery.GetType().GetMethod("SendLiveInfoAsync")!.Invoke(delivery,
                [thread, media, (Func<ProviderLiveReplayStream, int>)(_ => 0), CancellationToken.None])!;
            Check(await fallback && ((CardMessages)messages).LastSegments is [VideoSegment generic]
                && generic.Uri == "base64://" + Convert.ToBase64String(bytes), "URI-based delivery ignored the configured protocol.");

            // Exercise the registered-HTTP route separately; standalone replays now skip it.
            config.FileProtocol = 2;
            var registered = await services.BuildLocalVideoSegmentAsync(config, new("抖音", "replay", path, uri));
            Check(registered.RegisteredToHttpServer, "Expected an HTTP registration.");
            Check((await services.SendSegmentsAsync(source, [registered.Segment])).MessageId == "sent", "Registered local media did not send.");

            var outside = Path.Combine(root, "outside.mp4");
            File.WriteAllBytes(outside, bytes);
            var unowned = await services.BuildLocalVideoSegmentAsync(config, new("抖音", "outside", outside, null));
            try
            {
                await services.SendSegmentsAsync(source, [unowned.Segment]);
                throw new InvalidOperationException("An HTTP registration granted access to an unowned file.");
            }
            catch (NotSupportedException) { }
            Check(sends == 4, "Expected exactly one upload per protocol and one for the registered URL.");
            Console.WriteLine("PASS ReplayStreamsOwnedFilesAsync: QQ 0/1/2 and registered HTTP are byte-identical; an unowned file was rejected.");
        }
        finally
        {
            runtime.GetMethod("ForgetTemporaryDirectory")!.Invoke(null, [owned]);
            factory.SetValue(null, previous);
        }
    }

    private static IDisposable CreateHost(IBotContext? bot, PluginConfig config) =>
        (IDisposable)Activator.CreateInstance(PluginType("ProviderHostServices"), bot, config)!;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

public class VideoDeliveryProbe : DispatchProxy
{
    private Func<MethodInfo, object?[], object?> _invoke = null!;

    internal static T Create<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        var proxy = Create<T, VideoDeliveryProbe>();
        ((VideoDeliveryProbe)(object)proxy)._invoke = invoke;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) => _invoke(method!, args ?? []);
}
