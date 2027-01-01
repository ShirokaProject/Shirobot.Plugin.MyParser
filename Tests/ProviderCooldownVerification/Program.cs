using System.Reflection;
using MyParser.Provider.BiliBili.Views;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

if (args is ["--clean-links"])
{
    await CleanLinkVerification.RunAsync();
    return;
}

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
Check(!defaults.AutoParseYouTubeLinks && !defaults.AutoParseXLinks
    && !defaults.ConfirmEnableYouTube && !defaults.ConfirmEnableX,
    "YouTube and X auto-parsing and confirmations must default to off.");
Check(defaults.EnableParseDebounce && defaults.ParseDebounceSeconds == 3, "Parse debounce must default to three seconds.");
Check(defaults.ParseSpamBlockSeconds == 60, "Parse spam block must default to one minute.");

var managerType = typeof(BiliArticleDocument).Assembly.GetType("Shirobot.Plugin.MyParser.ParseTaskManager", true)!;
var manager = Activator.CreateInstance(managerType, [defaults])!;
var enter = managerType.GetMethod("IsDuplicateParse")!;
var enterText = managerType.GetMethod("IsDuplicateText")!;
var isSpamBlocked = managerType.GetMethod("IsSpamBlocked")!;
var queueAsync = managerType.GetMethod("QueueAsync")!;
const string video = "https://www.bilibili.com/video/BV1rxp86jEYH/";
var groupA = new Channel("100", ChannelType.Group);
var groupB = new Channel("200", ChannelType.Group);

(bool Blocked, TimeSpan Remaining) Try(string platform, Channel channel, string url = video, string provider = "bilibili",
    string instance = "test", ParseRequestMode mode = ParseRequestMode.Full)
{
    var message = new MessageEvent
    {
        Platform = platform, InstanceId = instance, Channel = channel, MessageId = "test",
        Sender = new User("tester"), Segments = [],
    };
    object?[] arguments = [message, provider, url, mode, null];
    var blocked = (bool)enter.Invoke(manager, arguments)!;
    return (blocked, (TimeSpan)arguments[4]!);
}

Check(!Try("qq", groupA).Blocked, "First request in group A must pass.");
var duplicate = Try("qq", groupA, video + "?share_source=copy_link");
Check(duplicate.Blocked && duplicate.Remaining > TimeSpan.Zero && duplicate.Remaining <= TimeSpan.FromSeconds(3),
    "The same work in the same group must be debounced for three seconds.");
Check(!Try("qq", groupA, video + "?p=2").Blocked, "Selecting another part must pass immediately.");
Check(Try("qq", groupA, video + "?p=2&share_source=copy").Blocked, "Duplicate requests for the same part must remain on cooldown.");
Check(!Try("qq", groupB).Blocked, "Group A must not put group B on cooldown.");
Check(Try("qq", groupB).Blocked, "Group B must have its own cooldown.");
Check(!Try("telegram", groupA).Blocked, "Matching group IDs on different platforms must remain independent.");
Check(!Try("qq", new Channel("100", ChannelType.Direct)).Blocked, "Direct messages must not share group cooldowns.");
Check(!Try("qq", groupA, provider: "other").Blocked, "Different providers must remain independent.");
Check(!Try("qq", groupA, instance: "other").Blocked, "Adapter instances sharing a channel ID must remain independent.");
Check(!Try("qq", groupA, mode: ParseRequestMode.CommentsOnly).Blocked, "Comment-only requests must be distinct from full parses.");
Check(!Try("qq", groupA, "https://www.bilibili.com/video/BV1JLpY6DEWU").Blocked, "Different works in the same group must pass.");

foreach (var (provider, first, alias, different) in new[]
{
    ("bilibili", video, "https://m.bilibili.com/video/BV1rxp86jEYH/?vd_source=x", video + "?p=2"),
    ("douyin", "https://www.douyin.com/note/7724729758549855538",
        "https://www.iesdouyin.com/share/slides/7724729758549855538/?share_token=x",
        "https://www.douyin.com/note/7724729758549855539"),
    ("heybox", "https://api.xiaoheihe.cn/v3/bbs/app/api/web/share?link_id=123456&h_src=x",
        "https://www.xiaoheihe.cn/bbs/link/123456", "https://api.xiaoheihe.cn/v3/bbs/app/api/web/share?link_id=123457"),
    ("neteasecloudmusic", "https://music.163.com/album?id=123",
        "https://music.163.com/#/album?id=123&uct2=x", "https://music.163.com/album?id=124"),
    ("neteasecloudmusic", "https://music.163.com/song?id=123",
        "https://music.163.com/#/song?id=123&uct2=x", "https://music.163.com/song?id=124"),
    ("youtube", "https://www.youtube.com/watch?v=AbCdEfGhIJK",
        "https://youtu.be/AbCdEfGhIJK?si=x", "https://www.youtube.com/watch?v=AbCdEfGhIJL"),
    ("x", "https://x.com/user/status/1001", "https://twitter.com/user/status/1001?s=20", "https://x.com/user/status/1002"),
})
{
    var channel = new Channel("aliases-" + first, ChannelType.Group);
    Check(!Try("qq", channel, first, provider).Blocked && Try("qq", channel, alias, provider).Blocked
        && !Try("qq", channel, different, provider).Blocked, $"{provider}: alias or distinct work was misclassified.");
}
var netease = new Channel("album-song", ChannelType.Group);
Check(!Try("qq", netease, "https://music.163.com/album?id=123", "neteasecloudmusic").Blocked &&
    !Try("qq", netease, "https://music.163.com/song?id=123", "neteasecloudmusic").Blocked,
    "An album and a song with the same numeric ID must remain distinct.");
var unknown = new Channel("unrecognized", ChannelType.Group);
Check(!Try("qq", unknown, "https://example.com/share?id=1", "other").Blocked &&
    !Try("qq", unknown, "https://example.com/share?id=2", "other").Blocked,
    "Unknown selectors must not collapse different works.");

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
defaults.EnableParseDebounce = false;
Check(!Try("qq", groupA).Blocked && !Try("qq", groupA).Blocked, "Disabled debounce must accept every new message.");
defaults.EnableParseDebounce = true;
defaults.ParseDebounceSeconds = 1;
var expiry = new Channel("expiry", ChannelType.Group);
Check(!Try("qq", expiry).Blocked && Try("qq", expiry).Remaining is { TotalSeconds: > 0 and <= 1 },
    "The configured debounce duration was ignored.");
await Task.Delay(TimeSpan.FromMilliseconds(1100));
Check(!Try("qq", expiry).Blocked, "The same work did not reopen after the configured interval.");

// Sliding window reset: repeated hits before expiry keep extending the cooldown.
defaults.ParseDebounceSeconds = 1;
defaults.ParseSpamBlockSeconds = 0;
(bool Blocked, TimeSpan Remaining) TryText(Channel channel, string text, string sender = "tester",
    string platform = "qq", string instance = "test", ParseRequestMode mode = ParseRequestMode.Full)
{
    var message = new MessageEvent
    {
        Platform = platform, InstanceId = instance, Channel = channel, MessageId = "text",
        Sender = new User(sender), Segments = [],
    };
    object?[] arguments = [message, text, mode, null];
    var blocked = (bool)enterText.Invoke(manager, arguments)!;
    return (blocked, (TimeSpan)arguments[3]!);
}
bool CheckSpamBlocked(Channel channel, string sender, out TimeSpan remaining, string platform = "qq", string instance = "test")
{
    var message = new MessageEvent
    {
        Platform = platform, InstanceId = instance, Channel = channel, MessageId = "spam",
        Sender = new User(sender), Segments = [],
    };
    object?[] arguments = [message, null];
    var blocked = (bool)isSpamBlocked.Invoke(manager, arguments)!;
    remaining = (TimeSpan)arguments[1]!;
    return blocked;
}

var slidingWork = new Channel("sliding-work", ChannelType.Group);
Check(!Try("qq", slidingWork).Blocked, "First work request must pass.");
await Task.Delay(TimeSpan.FromMilliseconds(600));
var resetWork = Try("qq", slidingWork, video + "?share_source=copy");
Check(resetWork.Blocked && resetWork.Remaining == TimeSpan.FromSeconds(1),
    "Duplicate work hit must reset the debounce window.");
await Task.Delay(TimeSpan.FromMilliseconds(600));
Check(Try("qq", slidingWork).Blocked, "Work debounce window did not reset on duplicate hit.");

var slidingText = new Channel("sliding-text", ChannelType.Group);
const string shareText = "7.69 复制打开抖音 https://v.douyin.com/1U_Cb77G14M/";
Check(!TryText(slidingText, shareText).Blocked, "First raw text must pass.");
await Task.Delay(TimeSpan.FromMilliseconds(600));
Check(TryText(slidingText, shareText).Blocked, "Duplicate raw text must hit debounce.");
await Task.Delay(TimeSpan.FromMilliseconds(600));
Check(TryText(slidingText, shareText).Blocked, "Raw text debounce window did not reset on duplicate hit.");
Check(!TryText(slidingText, shareText, mode: ParseRequestMode.CommentsOnly).Blocked,
    "Different parse modes must keep independent text hash windows.");
await Task.Delay(TimeSpan.FromMilliseconds(1100));
Check(!TryText(slidingText, shareText).Blocked, "Raw text debounce did not reopen after quiet period.");

// QueueAsync must skip duplicate text synchronously before invoking action.
var queueChannel = new Channel("queue-skip", ChannelType.Group);
var queuedRuns = 0;
async Task QueueOnce(string id, string text, string sender = "spammer")
{
    var msg = new MessageEvent
    {
        Platform = "qq", InstanceId = "test", Channel = queueChannel, MessageId = id,
        Sender = new User(sender), Segments = [], Timestamp = DateTimeOffset.UtcNow,
    };
    Func<CancellationToken, Task> action = _ =>
    {
        Interlocked.Increment(ref queuedRuns);
        return Task.CompletedTask;
    };
    var autoTrigger = Enum.Parse(queueAsync.GetParameters()[1].ParameterType, "Auto");
    await (Task)queueAsync.Invoke(manager, [msg, autoTrigger, action, text, ParseRequestMode.Full])!;
}
await QueueOnce("m1", shareText);
await QueueOnce("m2", shareText);
await Task.Delay(TimeSpan.FromMilliseconds(100));
Check(queuedRuns == 1, "QueueAsync must invoke action only once for duplicate raw text.");

// Spam blacklist triggers after 5 duplicate hits and isolates by sender and conversation.
defaults.ParseDebounceSeconds = 3;
defaults.ParseSpamBlockSeconds = 1;
var spamChannel = new Channel("spam-block", ChannelType.Group);
Check(!TryText(spamChannel, shareText, "abuser").Blocked, "First request from abuser must pass.");
for (var hit = 1; hit <= 4; hit++)
{
    Check(TryText(spamChannel, shareText, "abuser").Blocked, $"Duplicate hit {hit} must be blocked by debounce.");
    Check(!CheckSpamBlocked(spamChannel, "abuser", out _), $"Abuser must not be blacklisted after only {hit} duplicate hits.");
}
Check(TryText(spamChannel, shareText, "abuser").Blocked, "5th duplicate hit must be blocked.");
Check(CheckSpamBlocked(spamChannel, "abuser", out var blockRemaining)
    && blockRemaining > TimeSpan.Zero && blockRemaining <= TimeSpan.FromSeconds(1),
    "Abuser must be spam-blocked after reaching the duplicate threshold.");
Check(!CheckSpamBlocked(spamChannel, "innocent", out _), "Spam block must not affect other users in the same group.");
Check(!CheckSpamBlocked(new Channel("other-group", ChannelType.Group), "abuser", out _),
    "Spam block must be isolated per conversation.");
Check(!CheckSpamBlocked(spamChannel, "abuser", out _, platform: "telegram"),
    "Spam block must be isolated per platform.");
Check(!CheckSpamBlocked(spamChannel, "abuser", out _, instance: "other"),
    "Spam block must be isolated per adapter instance.");
await Task.Delay(TimeSpan.FromMilliseconds(1100));
Check(!CheckSpamBlocked(spamChannel, "abuser", out _), "Spam block did not expire after the configured duration.");

// Live-disabling spam block clears active blocking immediately.
Check(!TryText(spamChannel, shareText + " 2", "abuser").Blocked, "Fresh link after unban must pass.");
for (var hit = 0; hit < 5; hit++) TryText(spamChannel, shareText + " 2", "abuser");
Check(CheckSpamBlocked(spamChannel, "abuser", out _), "Abuser must be re-blocked after repeated duplicates.");
defaults.ParseSpamBlockSeconds = 0;
Check(!CheckSpamBlocked(spamChannel, "abuser", out _), "Setting ParseSpamBlockSeconds to 0 must disable blocking immediately.");

Console.WriteLine("Parse debounce verified: aliases, distinct works, modes and conversations, concurrency, sliding text/work windows, spam blacklist, and live settings.");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
