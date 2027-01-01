using System.Reflection;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Headless;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.CardRendering;

if (args is ["--video-delivery"])
{
    await VideoDeliveryVerification.RunAsync();
    return;
}

if (args is ["--youtube-video-thumbnail"])
{
    await YouTubeVideoThumbnailVerification.VerifyAsync();
    return;
}

await ArticlePageConcurrencyVerification.RunAsync();
if (args is ["--article-parallel"]) return;

AppBuilder.Configure<Application>().UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
// This console verifier has no dispatcher loop; only bitmap decoding needs Avalonia.
SynchronizationContext.SetSynchronizationContext(null);
var directory = Path.Combine(Path.GetTempPath(), "myparser-card-protocol-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
var runtime = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!;
RemoteImageCacheVerification.Run();
runtime.GetMethod("ResetForLoad")!.Invoke(null, null);
var factory = runtime.GetProperty("TemporaryDirectoryFactory")!;
var previousFactory = factory.GetValue(null);
factory.SetValue(null, (Func<TemporaryDirectory>)(() => new TemporaryDirectory(directory, DateTimeOffset.UtcNow.AddHours(1))));
var assembly = typeof(MyParser.Provider.Douyin.Parsing.DouyinParser).Assembly;
var renderer = DispatchProxy.Create<IAvaloniaRenderContext, CardRender>();
var messages = DispatchProxy.Create<IMessageContext, CardMessages>();
var bot = DispatchProxy.Create<IBotContext, CardBot>();
((CardBot)bot).Renderer = renderer;
((CardBot)bot).Messages = messages;
using var http = new HttpClient();
try
{
    using var imageFixture = new CardImageFixture();
    var heyboxConfig = new PluginConfig { HeyboxUseProxy = true, FileProtocol = 1, HttpProxy = imageFixture.Url };
    using (var lifetime = (IDisposable)Activator.CreateInstance(assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!, [bot, heyboxConfig])!)
    {
        var type = assembly.GetType("MyParser.Provider.Heybox.HeyboxMediaCardRenderer", true)!;
        var card = (IProviderMediaCardRenderer)Activator.CreateInstance(type,
            [new ProviderCardRenderContext(bot, heyboxConfig, (IProviderHostServices)lifetime)])!;
        foreach (var inlineImage in new string?[] { null, "thumbnail-unavailable", "article-image" })
        {
            var media = new ParsedMedia
            {
                ProviderId = "heybox", ProviderName = "小黑盒", MediaId = inlineImage ?? "without-image",
                Kind = ParsedMediaKind.Article, Title = "文章摘要", CoverUrl = imageFixture.Url + "share-icon",
                Content = inlineImage is null ? [] : [new() { Kind = MediaContentKind.Image, Url = imageFixture.Url + inlineImage }],
            };
            var uri = await card.RenderAsync(media, ProviderCardPurpose.Main);
            var preview = ((CardRender)renderer).LastModel as MyParser.Provider.Heybox.Views.HeyboxCardViewModel;
            if (uri is null || preview?.HasCover != (inlineImage == "article-image"))
                throw new Exception($"Heybox summary with {inlineImage ?? "no image"} returned cover={preview?.HasCover}, requests={imageFixture.Requests}.");
        }
    }

    foreach (var protocol in new[] { 0, 1, 2 })
    {
        var config = new PluginConfig { FileProtocol = protocol };
        using var lifetime = (IDisposable)Activator.CreateInstance(assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!, [bot, config])!;
        var services = (IProviderHostServices)lifetime;
        await CardCompressionVerification.VerifyAsync(services, (CardMessages)messages, protocol, http);
        foreach (var (name, id, kind, purpose) in new[]
        {
            ("MyParser.Provider.BiliBili.BilibiliMediaCardRenderer", "bilibili", ParsedMediaKind.Video, ProviderCardPurpose.Main),
            ("MyParser.Provider.BiliBili.BilibiliMediaCardRenderer", "bilibili-bangumi", ParsedMediaKind.Video, ProviderCardPurpose.Main),
            ("MyParser.Provider.BiliBili.BilibiliMediaCardRenderer", "bilibili", ParsedMediaKind.Live, ProviderCardPurpose.Main),
            ("MyParser.Provider.BiliBili.BilibiliMediaCardRenderer", "bilibili", ParsedMediaKind.Article, ProviderCardPurpose.Article),
            ("MyParser.Provider.Douyin.DouyinMediaCardRenderer", "douyin", ParsedMediaKind.Gallery, ProviderCardPurpose.Main),
            ("MyParser.Provider.Douyin.DouyinMediaCardRenderer", "douyin", ParsedMediaKind.Video, ProviderCardPurpose.Comments),
            ("MyParser.Provider.NetEaseCloudMusic.NetEaseMediaCardRenderer", "neteasecloudmusic", ParsedMediaKind.Track, ProviderCardPurpose.Main),
            ("MyParser.Provider.Heybox.HeyboxMediaCardRenderer", "heybox", ParsedMediaKind.Article, ProviderCardPurpose.Main),
            ("MyParser.Provider.Heybox.HeyboxMediaCardRenderer", "heybox", ParsedMediaKind.Article, ProviderCardPurpose.Article),
            ("MyParser.Provider.X.XMediaCardRenderer", "x", ParsedMediaKind.Article, ProviderCardPurpose.Main),
            ("MyParser.Provider.WeixinChannels.WeixinChannelsMediaCardRenderer", "weixinchannels", ParsedMediaKind.Video, ProviderCardPurpose.Main),
            ("Shirobot.Plugin.MyParser.MessageHandling.ProviderMediaCardRenderer", "other", ParsedMediaKind.Other, ProviderCardPurpose.Main),
        })
        {
            var beforeArrays = ((CardRender)renderer).ArrayRenders;
            var beforeFiles = ((CardRender)renderer).FileRenders;
            var media = new ParsedMedia { ProviderId = id, ProviderName = id, MediaId = "test", Kind = kind, Title = "test",
                Content = [new MediaContentBlock { Kind = MediaContentKind.Text, Text = "test comment", Attributes = new Dictionary<string, string> { ["category"] = "comment" } }] };
            var type = assembly.GetType(name, true)!;
            string? uri;
            if (id == "other")
            {
                var card = Activator.CreateInstance(type, [services])!;
                uri = await (Task<string?>)type.GetMethod("RenderAsync")!.Invoke(card, [media, CancellationToken.None])!;
            }
            else
            {
                var card = (IProviderMediaCardRenderer)Activator.CreateInstance(type, [new ProviderCardRenderContext(bot, config, services)])!;
                uri = await card.RenderAsync(media, purpose);
            }
            if (string.IsNullOrWhiteSpace(uri)) throw new Exception($"Card unexpectedly failed: {id}/{kind}/{purpose}");
            byte[] actual;
            if (protocol == 0)
            {
                if (!uri.StartsWith("base64://")) throw new Exception("Base64 selection ignored.");
                actual = Convert.FromBase64String(uri[9..]);
            }
            else if (protocol == 1)
            {
                var fileUri = new Uri(uri);
                if (!fileUri.IsFile) throw new Exception("File selection ignored: " + id);
                actual = await File.ReadAllBytesAsync(fileUri.LocalPath);
                if (!(bool)runtime.GetMethod("IsTemporaryFile")!.Invoke(null, [fileUri.LocalPath])!) throw new Exception("Card was not saved in host temporary storage.");
            }
            else
            {
                using var response = await http.GetAsync(uri);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType != "image/png") throw new Exception("HTTP card has incorrect MIME type.");
                actual = await response.Content.ReadAsByteArrayAsync();
            }
            if (!actual.SequenceEqual(CardRender.Png)) throw new Exception("Card bytes changed.");
            var renderProbe = (CardRender)renderer;
            if (protocol == 0 && renderProbe.FileRenders != beforeFiles || protocol != 0 && renderProbe.ArrayRenders != beforeArrays)
                throw new Exception("Card used the buffered renderer for File/HTTP transport.");
            if (renderProbe.RenderedFiles.Any(File.Exists)) throw new Exception("Renderer temporary file was not consumed.");
            await services.SendImageAsync(new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "source", Sender = new User("tester"), Channel = new Channel("test", ChannelType.Group), Segments = [] }, new ImageSegment(uri));
            if (((CardMessages)messages).LastUri != uri) throw new Exception("Sender changed the selected protocol.");
        }
        var noticeSource = new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "notice-source",
            Sender = new User("tester"), Channel = new Channel("test", ChannelType.Group), Segments = [] };
        config.QuoteReply = true;
        await services.ReplyNoticeAsync(config, noticeSource, "MyParser", "暂不支持该链接",
            "未找到可处理该链接的解析提供商。", "请检查链接是否完整。");
        var noticeSegments = ((CardMessages)messages).LastSegments;
        if (noticeSegments.OfType<QuoteSegment>().Single().MessageId != noticeSource.MessageId
            || noticeSegments.OfType<ImageSegment>().Single().Summary != "暂不支持该链接：未找到可处理该链接的解析提供商。")
            throw new Exception("Notice card lost quote or summary.");
        if (((CardRender)renderer).LastModel is not ProviderFailureCardViewModel { IsGeneric: true, Title: "暂不支持该链接" })
            throw new Exception("Notice did not use the generic status card.");
        var noticeUri = noticeSegments.OfType<ImageSegment>().Single().Uri;
        if (services.GetUriMode(noticeUri) != (protocol == 0 ? "base64" : protocol == 1 ? "file" : "http"))
            throw new Exception("Notice card ignored selected protocol.");
        foreach (var providerName in new[] { "Bilibili", "抖音", "网易云音乐" })
        {
            var error = new InvalidOperationException("private token or local path");
            await services.ReportFailureAsync(config, noticeSource, providerName, ProviderFailureKind.AuthenticationRequired, error);
            if (((CardRender)renderer).LastModel is not ProviderFailureCardViewModel { IsGeneric: true, OtherProviderName: "MyParser" } failureModel
                || ((CardMessages)messages).LastSegments is not [ImageSegment]
                || failureModel.Description.Contains("private token", StringComparison.Ordinal)
                || !failureModel.Hint.Contains("排查编号：", StringComparison.Ordinal))
                throw new Exception($"Group failure did not use the sanitized status card: {providerName}");
            config.SendProviderFailureCards = false;
            await services.ReportFailureAsync(config, noticeSource, providerName, ProviderFailureKind.AuthenticationRequired, error);
            var fallbackText = string.Concat(((CardMessages)messages).LastSegments.OfType<TextSegment>().Select(segment => segment.Text));
            if (((CardMessages)messages).LastSegments is not [TextSegment]
                || fallbackText.Split("排查编号：")[0].TrimEnd() != $"{failureModel.Title}：{failureModel.Description} {failureModel.Hint}".Split("排查编号：")[0].TrimEnd()
                || fallbackText.Split("排查编号：").Last().Length != 12)
                throw new Exception($"Group card and text fallback diverged: {providerName}");
            config.SendProviderFailureCards = true;
        }
        config.QuoteReply = false;
        if (protocol != 0)
        {
            using var lateCancellation = new CancellationTokenSource();
            CardRender.CancelAfterFileRender = lateCancellation;
            try
            {
                await services.RenderCardUriAsync<Avalonia.Controls.Border>(null, "test", "late-cancel", lateCancellation.Token);
                throw new Exception("Post-render cancellation ignored.");
            }
            catch (OperationCanceledException) when (lateCancellation.IsCancellationRequested) { }
            finally { CardRender.CancelAfterFileRender = null; }
            if (((CardRender)renderer).RenderedFiles.Any(File.Exists)) throw new Exception("Canceled file rendering left output.");
        }
        if (protocol == 2)
        {
            // Concurrent cards must share one HTTP listener.
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => services.BuildRenderedCardUriAsync(CardRender.Png, "test", index.ToString())));
            foreach (var uri in concurrent)
                if (!(await http.GetByteArrayAsync(uri)).SequenceEqual(CardRender.Png)) throw new Exception("Concurrent HTTP card failed.");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await services.BuildRenderedCardUriAsync(CardRender.Png, "test", "cancel", cancelled.Token); throw new Exception("Cancelled card unexpectedly succeeded."); }
        catch (OperationCanceledException) { }
        Console.WriteLine($"12 card branches and outgoing images verified: protocol={protocol}");
    }
    using (var lifetime = (IDisposable)Activator.CreateInstance(assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!,
        [bot, new PluginConfig { FileProtocol = 0 }])!)
    {
        var services = (IProviderHostServices)lifetime;
        var config = new PluginConfig();
        var source = new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "notice-fallback",
            Sender = new User("tester"), Channel = new Channel("test", ChannelType.Group), Segments = [] };
        var probe = (CardMessages)messages;
        foreach (var failure in new[] { "disabled", "render", "rejected" })
        {
            config.SendProviderFailureCards = failure != "disabled";
            CardRender.FailRender = failure == "render";
            probe.RejectImages = failure == "rejected";
            try
            {
                await services.ReplyNoticeAsync(config, source, "网易云音乐", "音频文件上传失败", "上传未完成。", "请稍后重试。");
                if (probe.LastSegments.OfType<ImageSegment>().Any()
                    || string.Concat(probe.LastSegments.OfType<TextSegment>().Select(segment => segment.Text))
                        != "音频文件上传失败：上传未完成。 请稍后重试。")
                    throw new Exception($"Notice text fallback failed: {failure}");
            }
            finally { CardRender.FailRender = false; probe.RejectImages = false; }
        }
        var before = probe.SendCount;
        config.SendProviderFailureMessages = false;
        await services.ReplyNoticeAsync(config, source, "MyParser", "test", "disabled");
        config.SendProviderFailureMessages = true;
        config.SendProviderFailureMessagesToGroups = false;
        await services.ReplyNoticeAsync(config, source, "MyParser", "test", "group disabled");
        if (probe.SendCount != before) throw new Exception("Notice ignored failure-message switches.");
        Console.WriteLine("Generic notice cards, text fallback and message switches verified.");
    }
    if (args is ["--status-cards"]) return;
    var requestsBeforeCacheCheck = imageFixture.Requests;
    foreach (var protocol in new[] { 1, 0, 1, 2, 0 })
    {
        using var lifetime = (IDisposable)Activator.CreateInstance(assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!,
            [bot, new PluginConfig { FileProtocol = protocol, HttpProxy = imageFixture.Url }])!;
        var services = (IProviderHostServices)lifetime;
        var image = await services.BuildProviderImageAsync(new ProviderImageBuildRequest("test", imageFixture.Url + "image", null, "picture", PersistLocalFile: false));
        var mode = services.GetUriMode(image.Uri);
        if (mode != (protocol == 0 ? "base64" : protocol == 1 ? "file" : "http")) throw new Exception($"Image cache ignored protocol switch: protocol={protocol}, mode={mode}, requests={imageFixture.Requests}.");
        if (protocol == 1 && (image.LocalPath is null || !File.Exists(image.LocalPath))) throw new Exception("File image was not persisted.");
    }
    if (imageFixture.Requests - requestsBeforeCacheCheck != 2) throw new Exception("Image cache did not reuse files across protocol changes.");

    using (var lifetime = (IDisposable)Activator.CreateInstance(assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!,
        [bot, new PluginConfig { FileProtocol = 1, HttpProxy = imageFixture.Url, MediaDownloadRetryCount = 2 }])!)
    {
        var image = await ((IProviderHostServices)lifetime).BuildProviderImageAsync(new ProviderImageBuildRequest("test", imageFixture.Url + "retry", null, "retry-image"));
        if (!new Uri(image.Uri).IsFile || imageFixture.RetryRequests != 3) throw new Exception("Remote image did not retry transient HTTP failures.");
    }
    using (var lifetime = (IDisposable)Activator.CreateInstance(assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!, [bot, new PluginConfig { FileProtocol = 1, HttpProxy = imageFixture.Url }])!)
    {
        var services = (IProviderHostServices)lifetime;
        CardRender.FailRender = true;
        var fallback = Activator.CreateInstance(assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.ProviderMediaCardRenderer", true)!, [services])!;
        var media = new ParsedMedia { ProviderId = "test", ProviderName = "test", MediaId = "fallback", CoverUrl = imageFixture.Url + "image" };
        var uri = await (Task<string?>)fallback.GetType().GetMethod("RenderAsync")!.Invoke(fallback, [media, CancellationToken.None])!;
        if (uri is null || !new Uri(uri).IsFile) throw new Exception("Card fallback ignored File selection.");
        CardRender.FailRender = false;
        factory.SetValue(null, (Func<TemporaryDirectory>)(() => throw new IOException("storage-failed")));
        try { await services.BuildRenderedCardUriAsync(CardRender.Png, "test", "fail"); throw new Exception("Failed File card silently changed protocol."); }
        catch (IOException) { }
    }
    Console.WriteLine("Remote image persistence/cache switches, HTTP concurrency, card fallback and storage failure verification passed.");

}
finally
{
    factory.SetValue(null, previousFactory);
    Directory.Delete(directory, true);
}

public class CardRender : DispatchProxy
{
    public static bool FailRender;
    public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");
    public static byte[]? OutputOverride { get; set; }
    public static CancellationTokenSource? CancelAfterFileRender { get; set; }
    public int ArrayRenders { get; private set; }
    public int FileRenders { get; private set; }
    public List<string> RenderedFiles { get; } = [];
    public object? LastModel { get; private set; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name is "RenderControlPngAsync" or "RenderControlPngToFileUriAsync")
        {
            if (args?[1] is not ControlRenderOptions options || options.Dpi != ControlRenderOptions.Default.Dpi * 1.5)
                throw new InvalidOperationException("Expected 150% of the host DPI.");
        }
        if (method.Name == "RenderControlPngAsync")
        {
            LastModel = args?[0];
            ArrayRenders++;
            return FailRender ? Task.FromException<byte[]>(new IOException("render-failed")) : Task.FromResult(OutputOverride ?? Png);
        }
        if (method.Name == "RenderControlPngToFileUriAsync")
        {
            LastModel = args?[0];
            FileRenders++;
            if (FailRender) return Task.FromException<string>(new IOException("render-failed"));
            var path = Path.Combine(Path.GetTempPath(), "myparser-card-probe-" + Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(path, OutputOverride ?? Png);
            RenderedFiles.Add(path);
            CancelAfterFileRender?.Cancel();
            return Task.FromResult(new Uri(path).AbsoluteUri);
        }
        throw new NotSupportedException(method.Name);
    }
}
public class CardBot : DispatchProxy
{
    public IRenderContext Renderer { get; set; } = null!;
    public IMessageContext Messages { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
    {
        "get_Render" => Renderer, "get_Message" => Messages, "GetAdapterExtension" => null,
        _ => throw new NotSupportedException(method.Name)
    };
}
public class CardMessages : DispatchProxy
{
    public string? LastUri { get; private set; }
    public MessageSegment[] LastSegments { get; private set; } = [];
    public int SendCount { get; private set; }
    public bool RejectImages { get; set; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        LastSegments = [];
        foreach (var value in args ?? [])
        {
            if (value is string text) LastSegments = [new TextSegment(text)];
            if (value is IEnumerable<MessageSegment> segments)
            {
                LastSegments = [.. LastSegments, .. segments];
            }
        }
        LastUri = LastSegments.OfType<ImageSegment>().SingleOrDefault()?.Uri;
        SendCount++;
        if (RejectImages && LastSegments.OfType<ImageSegment>().Any())
            return Task.FromException<SentMessage>(new IOException("image-rejected"));
        if (method!.ReturnType == typeof(Task<SentMessage>)) return Task.FromResult(new SentMessage("sent"));
        throw new NotSupportedException(method.Name);
    }
}

sealed class CardImageFixture : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly Task loop;
    private int requests;
    public int Requests => Volatile.Read(ref requests);
    private int retryRequests;
    public int RetryRequests => Volatile.Read(ref retryRequests);
    public string Url { get; }
    public CardImageFixture()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        Url = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(Url);
        listener.Start();
        loop = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext request;
                try { request = await listener.GetContextAsync(); } catch { break; }
                Interlocked.Increment(ref requests);
                if (request.Request.Url!.AbsolutePath == "/thumbnail-unavailable")
                {
                    request.Response.StatusCode = 404;
                    request.Response.Close();
                    continue;
                }
                if (request.Request.Url!.AbsolutePath == "/retry" && Interlocked.Increment(ref retryRequests) <= 2)
                {
                    request.Response.StatusCode = 503;
                    request.Response.Close();
                    continue;
                }
                request.Response.ContentType = "image/png";
                request.Response.ContentLength64 = CardRender.Png.Length;
                await request.Response.OutputStream.WriteAsync(CardRender.Png);
                request.Response.Close();
            }
        });
    }
    public void Dispose() { listener.Close(); loop.GetAwaiter().GetResult(); }
}
