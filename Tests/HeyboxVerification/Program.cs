using System.Net;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MyParser.Provider.Heybox.Models;
using MyParser.Provider.Heybox.Parsing;
using MyParser.Provider.Heybox;
using Shirobot.Plugin.MyParser.MessageHandling;
using MyParser.Provider.Heybox.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Shirobot.Plugin.MyParser.Views;
using ShiroBot.SDK.Models;

if (args is ["--development-mode"])
{
    await DevelopmentModeVerification.RunAsync();
    return;
}

Equal("YT27P47", HeyboxSignature.Compute("/bbs/app/link/tree", 1700000001, "0123456789ABCDEF0123456789ABCDEF"));
Equal("YT27P47", HeyboxSignature.Compute("//bbs//app/link/tree/", 1700000001, "0123456789ABCDEF0123456789ABCDEF"));
Equal("a=b; x_xhh_tokenid=fresh", HeyboxApiClient.WithToken("Cookie: x_xhh_tokenid=old; a=b; X_XHH_TOKENID=duplicate", "fresh"));
Equal("https://img.test/image.jpeg", HeyboxPostReader.OriginalImageUrl("https://img.test/image/thumb.jpeg?thumbnail/850x1450"));
Equal("-48000001020000web", HeyboxDeviceToken.BuildFingerprint(new Dictionary<string, object>
{
    ["z"] = "web", ["a"] = -480, ["b"] = 102,
}));
VerifyDeviceRequest();
VerifyPost();
VerifyLivePhotoGallery();
await VerifyCompleteLayout();
await VerifyArticleRenderer(new ParsedMedia
{
    ProviderId = "heybox", ProviderName = "小黑盒", MediaId = "long-article", Kind = ParsedMediaKind.Article,
    Content = Enumerable.Range(0, 140).Select(index => new MediaContentBlock
    {
        Kind = MediaContentKind.Text, Text = $"Section {index}: " + new string('a', 180),
    }).ToArray(),
});
await VerifyRequests();
await VerifyArticleDelivery();
Console.WriteLine("Heybox verification passed.");

static void VerifyDeviceRequest()
{
    var request = HeyboxDeviceToken.CreateRequest();
    Equal(128, Convert.FromBase64String((string)request["ep"]).Length);
    Equal(0, Convert.FromHexString((string)request["data"]).Length % 16);
    using var rsa = RSA.Create(2048);
    var encoded = HeyboxDeviceToken.CreateRequest(rsa);
    var uid = rsa.Decrypt(Convert.FromBase64String((string)encoded["ep"]), RSAEncryptionPadding.Pkcs1);
    using var aes = Aes.Create();
    aes.Key = Encoding.ASCII.GetBytes(Convert.ToHexString(MD5.HashData(uid)).ToLowerInvariant()[..16]);
    var envelope = aes.DecryptCbc(Convert.FromHexString((string)encoded["data"]), "0102030405060708"u8, PaddingMode.None);
    using var compressed = new MemoryStream(Convert.FromBase64String(Encoding.ASCII.GetString(envelope).TrimEnd('\0')));
    using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
    using var payload = JsonDocument.Parse(gzip);
    string Field(string name, string key)
    {
        using var des = DES.Create();
        des.Key = Encoding.ASCII.GetBytes(key);
        return Encoding.UTF8.GetString(des.DecryptEcb(
            Convert.FromBase64String(payload.RootElement.GetProperty(name).GetString()!), PaddingMode.None)).TrimEnd('\0');
    }
    Equal(HeyboxBrowserProfile.UserAgent, Field("bj", "k92crp1t"));
    Equal(HeyboxDeviceToken.UserAgent, Field("bj", "k92crp1t"));
    Equal("965cd663", Field("yk", "snrn887t"));
    Equal("-480", Field("as", "1uv05lj5"));
    Equal("Win32", Field("gm", "pakxhcd2"));
    Equal("https://www.xiaoheihe.cn/", Field("cf", "y95hjkoo"));
    Equal("", Field("ab", "y7bmrjlc"));
    Equal("1920_1080_24_1", Field("hf", "whxqm2a7"));
    Equal("523_203_1280_1584_1920_1080_1920_1032", Field("zx", "cpmjjgsu"));
    Equal(HeyboxBrowserProfile.Plugins, Field("kq", "v51m3pzl"));
    foreach (var value in new[] { "", "12345678", "123456789", "中文" })
    {
        using var des = DES.Create();
        des.Key = "uy7mzc4h"u8.ToArray();
        var raw = des.DecryptEcb(Convert.FromBase64String(HeyboxDeviceToken.EncryptField(value, "uy7mzc4h")), PaddingMode.None);
        Equal(value, Encoding.UTF8.GetString(raw).TrimEnd('\0'));
        Equal((Encoding.UTF8.GetByteCount(value) / 8 + 1) * 8, raw.Length);
    }
}

static void VerifyPost()
{
    var body = JsonSerializer.Serialize(new object[]
    {
        new { type = "html", text = "<h2>Heading</h2><p>Hello &amp; world</p><img src=\"https://img.test/body.jpg\"><h4 class=\"img-desc\">Caption</h4>" },
        new { type = "img", url = "https://img.test/second.jpg" },
        new { type = "video", url = "https://video.test/play.m3u8" },
        new { type = "gif", url = "https://img.test/animation.gif" },
    });
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        status = "ok",
        result = new
        {
            link = new
            {
                title = "Post", text = body, is_article = 0, use_concept_type = 0, has_video = 0, click = 0, comment_num = "12",
                user = new { username = "Author", userid = 123, avatar = "https://img.test/avatar.jpg" },
            },
            recommendations = new[] { new { image = "https://img.test/unrelated.jpg" } },
        },
    }));
    var post = HeyboxPostReader.Read(document.RootElement, "https://www.xiaoheihe.cn/app/bbs/link/1", "1");
    Equal("Author", post.AuthorName);
    Equal("123", post.AuthorId);
    Equal(true, post.IsArticle);
    Equal(3, post.ImageUrls.Count);
    Equal(1, post.VideoUrls.Count);
    Equal(12L, post.CommentCount);
    Equal<long?>(null, post.ViewCount);
    Equal("Caption", post.Blocks.First(block => block.Type == HeyboxArticleBlockType.Image).Caption);
    Equal(HeyboxArticleTextStyle.Heading, post.Blocks[0].TextStyle);
    if (post.ImageUrls.Any(url => url.Contains("avatar") || url.Contains("unrelated"))) throw new Exception("Unrelated media.");
    if (!post.PlainText!.Contains("Hello & world")) throw new Exception("Missing body.");
    using var empty = JsonDocument.Parse("""{"status":"ok","result":{}}""");
    Throws<HeyboxParseException>(() => HeyboxPostReader.Read(empty.RootElement, "", "1"));
    VerifyArticlePresentation(post);
    VerifyArticleImages();
}

static void VerifyLivePhotoGallery()
{
    var body = JsonSerializer.Serialize(new object[]
    {
        new { type = "text", text = "Gallery" },
        new { type = "img", url = "https://img.test/still.jpg" },
        new { type = "html", text = "<img src=\"https://imgheybox.max-c.com/live/a.webp\">" },
        new { type = "img", url = "https://img.test/b.webp?thumbnail/850x1450", live_url = "https://video.test/b.mov" },
        new { type = "img", url = "https://imgheybox1.max-c.com/live/a.webp?thumbnail/850x1450", live_url = "//video.test/a.mov?x=1&amp;y=2" },
        new { type = "img", url = "https://img.test/c.jpg", live_url = "file:///invalid.mov" },
    });
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        result = new { link = new { text = body, has_video = 0, use_concept_type = 1 } },
    }));
    var config = new PluginConfig();
    using var provider = new HeyboxParseProvider(new HeyboxParser(config));
    var media = provider.MapPost(HeyboxPostReader.Read(document.RootElement, "", "live"));
    Equal(ParsedMediaKind.Gallery, media.Kind);
    Equal(4, media.Assets.Count);
    Equal(true, media.Assets.All(asset => asset.Kind == MediaAssetKind.Image));
    Equal("https://img.test/b.webp", media.Assets[2].Url);

    IProviderMediaPresentation module = new HeyboxProviderModule();
    var gallery = module.Describe(media, config).Gallery!;
    Equal(2, gallery.LivePhotos.Count);
    Equal(new LivePhotoPresentation("https://video.test/a.mov?x=1&y=2", 3), gallery.LivePhotos[1]);
    Equal(new LivePhotoPresentation("https://video.test/b.mov", 3), gallery.LivePhotos[2]);
    config.SendVideoSegment = false;
    Equal(0, module.Describe(media, config).Gallery?.LivePhotos.Count ?? 0);
}

static void VerifyArticlePresentation(HeyboxParseResult post)
{
    VerifyArticleMediaPresentation(new ParsedMedia
    {
        ProviderId = "heybox", ProviderName = "小黑盒", MediaId = post.LinkId,
        Kind = post.IsArticle ? ParsedMediaKind.Article : ParsedMediaKind.Gallery,
    });
}

static void VerifyArticleMediaPresentation(ParsedMedia media)
{
    Equal(ParsedMediaKind.Article, media.Kind);
    var presentation = ((IProviderMediaPresentation)new HeyboxProviderModule()).Describe(media, new PluginConfig());
    Equal<string?>(null, presentation.ForwardArticleTitle);
    Equal(false, presentation.UseMainCard);
    Equal(CoverMode.RenderWithoutImage, presentation.CoverMode);
}

static void VerifyArticleImages()
{
    var body = JsonSerializer.Serialize(new object[]
    {
        new { type = "html", text = "<p>Before</p><img data-original=\"https://imgheybox.max-c.com/web/body/thumb.jpeg\"><p>After</p>" },
        new { type = "img", url = "https://imgheybox1.max-c.com/web/body/thumb.jpeg?thumbnail/850x1450" },
    });
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { result = new
    {
        link = new { title = "Article", text = body, is_article = 0, use_concept_type = 0 },
    } }));
    var article = HeyboxPostReader.Read(document.RootElement, "", "1");
    Equal(true, article.IsArticle);
    Equal(1, article.ImageUrls.Count);
    Equal("Before", article.Blocks[0].Text);
    Equal(HeyboxArticleBlockType.Image, article.Blocks[1].Type);
    Equal("After", article.Blocks[2].Text);
    Equal(3, article.Blocks.Count);
}

static async Task VerifyArticleRenderer(ParsedMedia media)
{
    var host = DispatchProxy.Create<IProviderHostServices, RenderHost>();
    var models = new List<HeyboxArticleDocumentViewModel>();
    ((RenderHost)(object)host).InvokeMethod = (method, arguments) =>
    {
        if (method.Name == "BuildProviderImageAsync")
            throw new NotSupportedException("Offline image loading.");
        if (method.Name != "RenderCardUriAsync") throw new NotSupportedException(method.Name);
        var page = arguments![0]!;
        var model = (HeyboxArticleDocumentViewModel)page.GetType().GetProperty("Model")!.GetValue(page)!;
        models.Add(model);
        return Task.FromResult("file:///heybox-article.png");
    };
    var renderer = new HeyboxMediaCardRenderer(new ProviderCardRenderContext(null!, new PluginConfig(), host));
    var cards = await renderer.RenderArticleAsync(media, paginate: true, default);
    Equal(1, cards.Count);
    Equal(1, models.Count);
    var expectedText = media.Content.Where(block => !string.IsNullOrWhiteSpace(block.Text)).Select(block => block.Text!.Trim()).ToArray();
    Equal(expectedText.Length, models[0].Blocks.Count);
    for (var index = 0; index < expectedText.Length; index++)
        Equal(expectedText[index], models[0].Blocks[index].Text);
}

static async Task VerifyCompleteLayout()
{
    var media = new ParsedMedia { ProviderId = "heybox", ProviderName = "小黑盒", MediaId = "layout" };
    foreach (var paginate in new[] { true, false })
    {
        var host = DispatchProxy.Create<IProviderHostServices, RenderHost>();
        var ranges = new List<(double Top, double Bottom)>();
        ((RenderHost)(object)host).InvokeMethod = (method, arguments) =>
        {
            var control = (Panel)Activator.CreateInstance(method.GetGenericArguments()[0])!;
            control.DataContext = arguments![0];
            control.Measure(Size.Infinity);
            control.Arrange(new Rect(control.DesiredSize));
            var content = control.Children[0];
            var scale = (content.RenderTransform as ScaleTransform)?.ScaleY ?? 1;
            var top = -content.Bounds.Y / scale;
            ranges.Add((top, top + control.DesiredSize.Height / scale));
            if (control.DesiredSize.Height * Shirobot.Plugin.MyParser.CardRendering.CardRenderSettings.Dpi / 96 > 12000.01) throw new Exception("Unbounded article image.");
            return Task.FromResult($"file:///page-{ranges.Count}.png");
        };
        var pages = await ArticlePreview<FixedHeightArticle>.RenderAsync(host, new object(), media, paginate, default, complete: true);
        Equal(paginate ? 5 : 1, pages.Count);
        Equal(0d, ranges[0].Top);
        if (Math.Abs(ranges[^1].Bottom - FixedHeightArticle.ArticleHeight) > 0.01)
            throw new Exception("Article tail was clipped.");
        for (var index = 1; index < ranges.Count; index++)
            if (ranges[index].Top > ranges[index - 1].Bottom)
                throw new Exception("Article pagination skipped content.");
    }
}

static async Task VerifyArticleDelivery()
{
    foreach (var scenario in new[] { "forward", "unsupported", "rejected" })
    {
        var host = DispatchProxy.Create<IProviderHostServices, RenderHost>();
        var images = new List<string>();
        var renders = new List<bool>();
        ((RenderHost)(object)host).InvokeMethod = (method, arguments) =>
        {
            if (method.Name == "SendSegmentsAsync")
            {
                if (scenario == "rejected") throw new NotSupportedException("Forward unavailable.");
                var raw = (RawSegment)((IReadOnlyList<MessageSegment>)arguments![1]!).Single();
                Equal(3, ((ShiroBot.Model.QQ.QOutgoingForward)raw.Payload).Messages.Count);
                return Task.FromResult(new SentMessage("forward"));
            }
            if (method.Name != "SendImageAsync") throw new NotSupportedException(method.Name);
            images.Add(((ImageSegment)arguments![1]!).Uri);
            return Task.FromResult(new SentMessage("image"));
        };
        using var replies = new ReplyDownloadSubscriptions();
        var sender = new ForwardFallbackSender(null, host, replies, () => scenario != "unsupported");
        var message = new MessageEvent
        {
            Platform = "qq", SelfId = "bot", MessageId = "source",
            Channel = Channel.Group("group"), Sender = new User("user"), Segments = [],
        };
        var id = await sender.SendArticleImagesAsync(message, (paginate, _) =>
        {
            renders.Add(paginate);
            return Task.FromResult<IReadOnlyList<string>>(paginate
                ? ["file:///page-1.png", "file:///page-2.png", "file:///page-3.png"] : ["file:///full.png"]);
        }, "Article", "article", default);
        Equal(scenario == "forward" ? "forward" : "image", id);
        Equal(scenario == "forward" ? 0 : 1, images.Count);
        if (images.Count > 0) Equal("file:///full.png", images[0]);
        Equal(scenario == "rejected" ? 2 : 1, renders.Count);
        if (scenario != "forward") Equal(false, renders[^1]);
    }
}

static async Task VerifyRequests()
{
    var apiCount = 0;
    var tokenCount = 0;
    using var http = new HttpClient(new Handler(async (request, ct) =>
    {
        if (request.Method == HttpMethod.Post)
        {
            tokenCount++;
            using var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Equal("heybox_website", data.RootElement.GetProperty("appId").GetString());
            return Json("""{"code":1100,"detail":{"deviceId":"device"}}""");
        }
        apiCount++;
        var cookie = request.Headers.GetValues("Cookie").Single();
        Equal("session=keep; x_xhh_tokenid=Bdevice", cookie);
        return Json("""{"status":"ok","result":{"link":{}}}""");
    }));
    var signatures = 0;
    using var result = await HeyboxApiClient.GetAsync(http,
        () => new Uri("https://api.xiaoheihe.cn/bbs/app/link/tree?n=" + ++signatures),
        "session=keep; x_xhh_tokenid=stale", default);
    Equal(1, apiCount);
    Equal(1, tokenCount);
    Equal(1, signatures);

    foreach (var status in new[] { "show_captcha", "lack_token", "login", "relogin", "failed", "unknown" })
    {
        apiCount = tokenCount = 0;
        using var rejected = new HttpClient(new Handler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                tokenCount++;
                return Task.FromResult(Json("""{"code":1100,"detail":{"deviceId":"device"}}"""));
            }
            apiCount++;
            return Task.FromResult(Json(JsonSerializer.Serialize(new { status })));
        }));
        await ThrowsAsync<HeyboxParseException>(async () =>
        {
            using var ignored = await HeyboxApiClient.GetAsync(rejected, () => new Uri("https://api.xiaoheihe.cn/test"), "", default);
        });
        Equal(1, apiCount);
        Equal(1, tokenCount);
    }

    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await ThrowsAsync<OperationCanceledException>(async () =>
    {
        using var ignored = await HeyboxApiClient.GetAsync(http, () => new Uri("https://api.xiaoheihe.cn/test"), "", cancelled.Token);
    });

    if (Environment.GetEnvironmentVariable("HEYBOX_LIVE_URL") is { Length: > 0 } url)
    {
        using var parser = new HeyboxParser(new PluginConfig());
        var provider = new HeyboxParseProvider(parser);
        var media = await provider.ParseAsync(url);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            media.MediaId, media.Title, Kind = media.Kind.ToString(),
            TextLength = media.Content.Sum(block => block.Text?.Length ?? 0),
            TextBlocks = media.Content.Count(block => !string.IsNullOrEmpty(block.Text)),
            Images = media.Assets.Count(asset => asset.Kind == MediaAssetKind.Image),
            LivePhotos = ((IProviderMediaPresentation)new HeyboxProviderModule()).Describe(media, new PluginConfig()).Gallery?.LivePhotos.Count ?? 0,
        }));
        if (media.Kind == ParsedMediaKind.Article)
        {
            VerifyArticleMediaPresentation(media);
            await VerifyArticleRenderer(media);
        }
        if (Environment.GetEnvironmentVariable("HEYBOX_RAW_PATH") is { Length: > 0 } output)
        {
            using var live = new HttpClient(SafeHttpTransport.CreateHandler());
            using var raw = await HeyboxApiClient.GetPostAsync(live, media.MediaId, "", default);
            await File.WriteAllTextAsync(output, raw.RootElement.GetRawText());
        }
    }
}

static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}.");
}
static void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return send(request, cancellationToken);
    }
}

public class RenderHost : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> InvokeMethod { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => InvokeMethod(targetMethod!, args);
}

public class FixedHeightArticle : Control
{
    public const double ArticleHeight = 13000;
    public FixedHeightArticle()
    {
        Width = 600;
        Height = ArticleHeight;
    }
}
