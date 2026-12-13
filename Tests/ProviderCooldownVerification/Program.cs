using System.Reflection;
using MyParser.Provider.BiliBili.Views;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

if (args is ["--message-recall"])
{
    await MessageRecallVerification.VerifyAsync();
    return;
}

if (args is ["--youtube"])
{
    await YouTubeVerification.VerifyAsync();
    return;
}

if (args is ["--youtube-live", var youtubeUrl])
{
    await YouTubeVerification.VerifyLiveAsync(youtubeUrl);
    return;
}

if (args is ["--youtube-download-live", var youtubeDownloadUrl, var youtubeOutput])
{
    await YouTubeVerification.VerifyLiveDownloadAsync(youtubeDownloadUrl, youtubeOutput);
    return;
}

if (args is ["--douyin-story"])
{
    await DouyinStoryVerification.VerifyAsync();
    return;
}

if (args is ["--douyin-share-command-live", var command])
{
    await DouyinShareCommandVerification.VerifyLiveAsync(command);
    return;
}

if (args is ["--douyin-share-command"])
{
    await DouyinShareCommandVerification.VerifyAsync();
    return;
}

if (args is ["--douyin-music-live", var share])
{
    await DouyinMusicVerification.VerifyLiveAsync(share);
    return;
}
await DouyinMusicVerification.VerifyAsync();
await DouyinShareCommandVerification.VerifyAsync();
await DouyinStoryVerification.VerifyAsync();

var defaults = new PluginConfig();
Check(!defaults.AutoParseYouTubeLinks && !defaults.AutoParseXLinks, "YouTube and X auto-parsing must default to off.");

var managerType = typeof(BiliArticleDocument).Assembly.GetType("Shirobot.Plugin.MyParser.ParseTaskManager", true)!;
var manager = Activator.CreateInstance(managerType, nonPublic: true)!;
var enter = managerType.GetMethod("TryEnterProviderCooldown")!;
const string video = "https://www.bilibili.com/video/BV1rxp86jEYH/";
var groupA = new Channel("100", ChannelType.Group);
var groupB = new Channel("200", ChannelType.Group);

(bool Blocked, string Identity, TimeSpan Remaining) Try(string platform, Channel channel, string url = video, string provider = "bilibili")
{
    object?[] arguments = [platform, channel, provider, url, null, null];
    var blocked = (bool)enter.Invoke(manager, arguments)!;
    return (blocked, (string)arguments[4]!, (TimeSpan)arguments[5]!);
}

Check(!Try("qq", groupA).Blocked, "First request in group A must pass.");
var duplicate = Try("qq", groupA, video + "?share_source=copy_link");
Check(duplicate.Blocked && duplicate.Remaining > TimeSpan.Zero, "The same work in the same group must remain on cooldown.");
Check(duplicate.Identity == video.TrimEnd('/'), "Different share links must normalize to the same work.");
Check(!Try("qq", groupA, video + "?p=2").Blocked, "Selecting another part must pass immediately.");
Check(Try("qq", groupA, video + "?p=2&share_source=copy").Blocked, "Duplicate requests for the same part must remain on cooldown.");
Check(!Try("qq", groupB).Blocked, "Group A must not put group B on cooldown.");
Check(Try("qq", groupB).Blocked, "Group B must have its own cooldown.");
Check(!Try("telegram", groupA).Blocked, "Matching group IDs on different platforms must remain independent.");
Check(!Try("qq", new Channel("100", ChannelType.Direct)).Blocked, "Direct messages must not share group cooldowns.");
Check(!Try("qq", groupA, provider: "other").Blocked, "Different providers must remain independent.");
Check(!Try("qq", groupA, "https://www.bilibili.com/video/BV1JLpY6DEWU").Blocked, "Different works in the same group must pass.");

const string localizedShare = "https://www.bilibili.com/zh-Hans/video/BV1YSsG69Exn/?p=2";
var urlParser = typeof(BiliArticleDocument).Assembly.GetType("MyParser.Provider.BiliBili.Parsing.BilibiliUrlParser", true)!;
object? ParseUrl(string method, string url) => urlParser.GetMethod(method)!.Invoke(null, [url]);
Check(ParseUrl("ClassifyLink", localizedShare)?.ToString() == "Video", "Localized share links must match the video provider.");
Check((string?)ParseUrl("ExtractBvid", localizedShare) == "BV1YSsG69Exn", "Localized share links must preserve their BV ID.");
Check((int?)ParseUrl("ExtractVideoPage", localizedShare) == 2, "Localized share links must preserve the selected part.");
Check((long?)ParseUrl("ExtractAid", "https://www.bilibili.com/zh-Hant/video/av123") == 123, "Traditional Chinese links must preserve AV IDs.");
Check(ParseUrl("ClassifyLink", "https://www.bilibili.com/unknown/video/BV1YSsG69Exn/")?.ToString() == "Unknown",
    "Arbitrary path prefixes must not be recognized.");
Check(!Try("qq", groupA, localizedShare).Blocked, "The first localized link must pass.");
Check(Try("qq", groupA, "https://www.bilibili.com/video/BV1YSsG69Exn/?p=2").Blocked,
    "Localized and canonical links must share a cooldown.");

const string festivalShare = "https://www.bilibili.com/festival/ProjectNordExpress?bvid=BV1aSei65EFe&p=1&share_source=QQ";
Check((string?)ParseUrl("ExtractStrictBilibiliUrl", festivalShare) == "https://www.bilibili.com/video/BV1aSei65EFe/?p=1",
    "Festival video links must normalize to their canonical video URL.");
Check(ParseUrl("ClassifyLink", festivalShare)?.ToString() == "Video", "Festival videos must match the video provider.");
Check((string?)ParseUrl("ExtractBvid", festivalShare) == "BV1aSei65EFe", "Festival links must preserve their BV ID.");
Check((int?)ParseUrl("ExtractVideoPage", festivalShare) == 1, "Festival links must preserve the selected part.");
Check((string?)ParseUrl("ExtractStrictBilibiliUrl",
    "https://www.bilibili.com/zh-Hans/festival/example?p=2&bvid=%42%56%31aSei65EFe")
    == "https://www.bilibili.com/video/BV1aSei65EFe/?p=2", "Encoded festival parameters must normalize.");
Check(ParseUrl("ClassifyLink", "https://www.bilibili.com/festival/example?bvid=invalid")?.ToString() == "Unknown",
    "Festival pages without a valid BV ID must not be treated as videos.");
Check(ParseUrl("ClassifyLink", "https://www.bilibili.com/unknown?bvid=BV1aSei65EFe")?.ToString() == "Unknown",
    "A BV query on arbitrary routes must not be treated as a video.");
Check(ParseUrl("ExtractStrictBilibiliUrl", "https://example.com/festival/example?bvid=BV1aSei65EFe") is null,
    "Festival normalization must not accept unrelated hosts.");
var normalizedFestival = (string)ParseUrl("ExtractStrictBilibiliUrl", festivalShare)!;
Check(!Try("qq", groupA, normalizedFestival).Blocked, "The first normalized festival link must pass.");
Check(Try("qq", groupA, "https://www.bilibili.com/video/BV1aSei65EFe/?p=1").Blocked,
    "Festival and canonical video links must share a cooldown.");

var lightAppExtractor = typeof(BiliArticleDocument).Assembly
    .GetType("MyParser.Provider.BiliBili.Parsing.BilibiliLightAppUrlExtractor", true)!
    .GetMethod("ExtractParseText")!;
string? ExtractCard(string payload) => (string?)lightAppExtractor.Invoke(null,
    [new MessageEvent
    {
        Platform = "qq-official", MessageId = "card", Channel = groupA, Sender = new User("sender"),
        Segments = [new RawSegment("qq-official", "light_app", new QIncomingLightApp("miniapp", payload))],
    }]);
Check(ExtractCard("""{"ark_type":"miniapp","fields":{"jump_url":"https://b23.tv/fiXZRMv"}}""") == "https://b23.tv/fiXZRMv",
    "Official miniapp jump URLs must be extracted.");
Check(ExtractCard("""{"ark_type":"miniapp","fields":{"jump_url":"bilibili://video/BV1YSsG69Exn"}}""")
    == "https://www.bilibili.com/video/BV1YSsG69Exn/", "Bilibili video deep links must be normalized.");
Check(ExtractCard("""{"ark_type":"miniapp","fields":{"source":"哔哩哔哩","preview":"https://qq.ugcimg.cn/cover"}}""") is null,
    "A preview without a jump address must not be treated as a video link.");
Check(ExtractCard("""
    {"app":"com.tencent.miniapp_01","meta":{"detail_1":{"url":"m.q.qq.com/a/s/example",
      "preview":"https:\/\/qq.ugcimg.cn\/cover","qqdocurl":"https:\/\/bili2233.cn\/vJKBsPh"}}}
    """) == "https://bili2233.cn/vJKBsPh", "Milky miniapps must use the Bilibili share URL, not the QQ wrapper.");

var pluginAssembly = typeof(BiliArticleDocument).Assembly;
var catalogType = pluginAssembly.GetType("Shirobot.Plugin.MyParser.ProviderCatalog", true)!;
var coordinatorType = pluginAssembly.GetType("Shirobot.Plugin.MyParser.MessageParseCoordinator", true)!;
var miniappConfig = new PluginConfig { AutoParseBilibiliLinks = true, AutoParseDouyinLinks = true };
using var catalog = (IDisposable)Activator.CreateInstance(catalogType, [null, miniappConfig, null])!;
catalogType.GetMethod("DiscoverModules")!.Invoke(catalog, null);
catalogType.GetMethod("CreateProviders")!.Invoke(catalog, null);
var coordinator = Activator.CreateInstance(coordinatorType, [null, miniappConfig, catalog, null, null])!;
var shouldAutoParse = coordinatorType.GetMethod("ShouldAutoParse")!;
var handleAutoParse = coordinatorType.GetMethod("HandleAutoParseAsync")!;

var originalSound = new MessageEvent
{
    Platform = "qq-official", MessageId = "douyin-music", Channel = groupA, Sender = new User("sender"),
    Segments = [new TextSegment(DouyinMusicVerification.Share)],
};
var registry = (ParseProviderRegistry)catalogType.GetProperty("Registry")!.GetValue(catalog)!;
Check((bool)shouldAutoParse.Invoke(coordinator, [originalSound])!
    && registry.FindProvider(originalSound, out var soundText)?.Id == "douyin"
    && soundText == DouyinMusicVerification.Share, "A new standalone sound share must enter auto-parse without a command.");
var ownResult = originalSound with { SelfId = originalSound.Sender.Id };
Check(!(bool)shouldAutoParse.Invoke(coordinator, [ownResult])!, "The bot must ignore its own links.");
await (Task)handleAutoParse.Invoke(coordinator, [ownResult])!;

foreach (var (provider, extractorName, url) in new[]
{
    ("BiliBili", "Bilibili", "https://b23.tv/fiXZRMv"),
    ("Heybox", "Heybox", "https://www.xiaoheihe.cn/bbs/link/123456"),
    ("NetEaseCloudMusic", "NetEase", "https://music.163.com/song?id=123456"),
})
{
    var extractor = pluginAssembly
        .GetType($"MyParser.Provider.{provider}.Parsing.{extractorName}LightAppUrlExtractor", true)!
        .GetMethod("ExtractParseText", [typeof(MessageEvent)])!;
    var app = new QIncomingLightApp("miniapp", $$$"""{"ark_type":"miniapp","fields":{"jump_url":"{{{url}}}"}}""");
    const string unrelated = "这跟刚才说的无关";

    MessageEvent Incoming(params MessageSegment[] segments) => new()
    {
        Platform = "qq-official", MessageId = "reply", Channel = groupA, Sender = new User("sender"),
        Segments = segments,
    };
    string? Extract(params MessageSegment[] segments) => (string?)extractor.Invoke(null, [Incoming(segments)]);

    var directCard = new RawSegment("qq-official", "light_app", app);
    var quote = new QuoteSegment("original") { Preview = url };
    var reply = new RawSegment("qq-official", "reply", new QIncomingReply("original")
    {
        Segments = [app],
    });

    Check(Extract(directCard) is { Length: > 0 }, $"{provider}: a newly sent miniapp must be recognized.");
    Check(Extract(quote, reply, new TextSegment(unrelated)) is null or unrelated,
        $"{provider}: an unrelated reply must not extract the quoted miniapp link.");
    Check(Extract(quote, reply, directCard) == Extract(directCard),
        $"{provider}: a new miniapp sent in a reply must still be recognized.");
    Check(!(bool)shouldAutoParse.Invoke(coordinator, [Incoming(quote, new TextSegment(unrelated))])!,
        $"{provider}: a plain quote and unrelated text must not trigger auto-parse.");
    Check(ReferenceEquals(handleAutoParse.Invoke(coordinator, [Incoming(quote, reply, new TextSegment(unrelated))]),
        Task.CompletedTask), $"{provider}: a wrapped quote must not queue a parse.");
    Check((bool)shouldAutoParse.Invoke(coordinator, [Incoming(quote, new TextSegment(url))])!,
        $"{provider}: a new link sent in a reply must still trigger auto-parse.");
}

Check((string?)ParseUrl("ExtractStrictBilibiliUrl", """https:\/\/b23.tv\/cPg3uTz""") == "https://b23.tv/cPg3uTz",
    "Escaped short links must be normalized before redirect resolution.");

var domains = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.Parsing.ShareLinkDomains", true)!;
string? SupportedLink(string text) => (string?)domains.GetMethod("ExtractSupportedLink")!.Invoke(null, [text]);
Check(!typeof(PluginConfig).GetProperties().Any(property => property.Name.EndsWith("LinkDomains", StringComparison.Ordinal)),
    "Share domains must not be configurable.");
foreach (var (host, platform, isShort) in new (string Host, string Platform, bool IsShort)[]
{
    ("www.bilibili.com", "Bilibili", false),
    ("B23.TV", "Bilibili", true),
    ("www.douyin.com", "Douyin", false),
    ("v.douyin.com", "Douyin", true),
    ("m.xiaoheihe.cn", "Heybox", false),
    ("music.163.com", "NetEase", false),
    ("163cn.tv", "NetEase", true),
    ("channels.weixin.qq.com", "Weixin", false),
    ("www.youtube.com", "YouTube", false),
    ("youtu.be", "YouTube", true),
    ("fxtwitter.com", "X", false),
    ("t.co", "X", true),
})
{
    var classified = domains.GetMethod("FindPlatform")!.Invoke(null, [host]);
    Check(classified?.ToString() == platform, $"{host}: expected {platform}.");
    Check((bool)domains.GetMethod("IsShortHost")!.Invoke(null, [classified, host])! == isShort
        && (bool)domains.GetMethod("IsSiteHost")!.Invoke(null, [classified, host])! != isShort,
        $"{host}: expected distinct short-link and site routes.");
}

Check(SupportedLink("分享 b23.tv/synthetic") == "https://b23.tv/synthetic",
    "A supported bare short link must be recognized.");
Check(ExtractCard("""{"ark_type":"miniapp","fields":{"jump_url":"https://b23.tv/synthetic"}}""")
    == "https://b23.tv/synthetic", "Card links must use the same built-in domains.");
foreach (var host in new[] { "mirror.example.org", "b23.tv.example.org", "sub.b23.tv", "notdouyin.com" })
    Check(SupportedLink($"https://{host}/synthetic") is null, $"{host}: unsupported host must be rejected.");

var accepted = 0;
Parallel.For(0, 32, _ =>
{
    if (!Try("qq", new Channel("concurrent", ChannelType.Group)).Blocked) Interlocked.Increment(ref accepted);
});
Check(accepted == 1, "Concurrent duplicates in one group must accept exactly one request.");
Console.WriteLine("Same-group cooldown, cross-group/platform/channel/provider isolation and concurrent duplicate checks passed.");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
