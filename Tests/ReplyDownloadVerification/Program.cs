using System.Reflection;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

var callbacks = new List<ReplyMessageHandler>();
var subscriptionsDisposed = 0;
var messages = DispatchProxy.Create<IMessageContext, TestProxy>();
((TestProxy)(object)messages).Call = (method, args) =>
{
    if (method.Name == "GetMessageCapabilities") return null;
    Check(method.Name == "SubscribeReply", "Must register a reply subscription.");
    Check(((MessageReference)args![0]!).MessageId == "voice", "Must associate the sent voice message.");
    Check(!(bool)args[3]!, "Unrelated replies must not consume the subscription.");
    callbacks.Add((ReplyMessageHandler)args[2]!);
    var subscription = DispatchProxy.Create<IReplySubscription, TestProxy>();
    ((TestProxy)(object)subscription).Call = (_, _) => { subscriptionsDisposed++; return null; };
    return subscription;
};
var bot = DispatchProxy.Create<IBotContext, TestProxy>();
((TestProxy)(object)bot).Call = (method, _) => method.Name == "get_Message" ? messages : throw new Exception(method.Name);
var provider = DispatchProxy.Create<IParseProvider, TestProxy>();
((TestProxy)(object)provider).Call = (method, _) => method.Name == "get_Id" ? "neteasecloudmusic" : "网易云音乐";
var uploads = new List<string>();
var notices = new List<string>();
var failUpload = false;
var voiceSends = 0;
var silkBuilds = 0;
var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp3");
var services = DispatchProxy.Create<IProviderHostServices, TestProxy>();
((TestProxy)(object)services).Call = (method, args) => method.Name switch
{
    "SendSegmentsAsync" => SendVoice(args!),
    "DownloadProviderAudioAsync" => Task.FromResult((new Uri(path).AbsoluteUri, path)),
    "BuildSilkRecordVariantsAsync" => EncodeSilk(),
    "BuildRecordUriAsync" => Task.FromResult("file:///encoded.silk"),
    "ReactAsync" => Task.CompletedTask,
    "UploadLocalFileAsync" => Upload(args!),
    "ReplyNoticeAsync" => Notice(args!),
    _ => throw new Exception(method.Name)
};
Task<SentMessage> SendVoice(object?[] args)
{
    Check(((IReadOnlyList<MessageSegment>)args[1]!).Single() is AudioSegment, "Must send a native voice segment.");
    voiceSends++;
    return Task.FromResult(new SentMessage("voice"));
}
Task<IReadOnlyList<ProviderRecordVariant>> EncodeSilk()
{
    silkBuilds++;
    return Task.FromResult<IReadOnlyList<ProviderRecordVariant>>([new("silk", "encoded", "", "/encoded.silk", 24000)]);
}
Task<string> Upload(object?[] args)
{
    if (failUpload) throw new IOException("cache removed");
    uploads.Add((string)args[2]!);
    return Task.FromResult("uploaded");
}
Task Notice(object?[] args)
{
    notices.Add(string.Join(" ", args.Skip(3)));
    return Task.CompletedTask;
}
var config = new PluginConfig { EnableSilkEncoding = true };
var context = new ProviderMessageHandlerContext(bot, config, provider, services)
{
    Module = new MyParser.Provider.NetEaseCloudMusic.NetEaseCloudMusicProviderModule(),
};
var type = typeof(MyParserPlugin).Assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
using var handler = (IDisposable)Activator.CreateInstance(type, context)!;
var present = type.GetMethod("PresentAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
var source = Message("original");
var media = new ParsedMedia
{
    ProviderId = "neteasecloudmusic", ProviderName = "网易云音乐", MediaId = "123", Kind = ParsedMediaKind.Track,
    Assets = [new MediaAsset { Kind = MediaAssetKind.Audio, Url = "https://example.test/music", FileExtension = "mp3" }]
};
await (Task)present.Invoke(handler, [source, media, false, CancellationToken.None])!;
Check(voiceSends == 1 && silkBuilds == 1 && uploads.Count == 0, "NetEase must prefer group voice by default.");
Check(callbacks.Count == 1, "Voice delivery must register its download callback.");
await callbacks[0](Message("hello"));
await callbacks[0](Message("dl", "other"));
await callbacks[0](Message("dl", instance: "two"));
Check(uploads.Count == 0, "Unrelated replies, groups and instances must not upload.");
await callbacks[0](Message(" DL "));
await callbacks[0](Message("dl"));
await callbacks[0](Message("MP3"));
Check(uploads.Count == 3 && uploads.All(p => p == path), "Repeated dl / mp3 replies must upload the original MP3 instead of Silk.");
failUpload = true;
await callbacks[0](Message("dl"));
Check(notices.Last().Contains("过期"), "Missing audio cache must provide recovery instructions.");
handler.Dispose();
Check(subscriptionsDisposed == 1, "Unload must dispose subscriptions.");
await callbacks[0](Message("dl"));
Check(notices.Count == 1, "Disposed subscriptions must not upload.");

config.PreferNetEaseCloudMusicGroupVoice = false;
failUpload = false;
uploads.Clear();
using var fileHandler = (IDisposable)Activator.CreateInstance(type, context)!;
foreach (var platform in new[] { "qq", "qq-official" })
    await (Task)present.Invoke(fileHandler, [source with { Platform = platform }, media, false, CancellationToken.None])!;
Check(uploads.SequenceEqual([path, path]) && voiceSends == 1 && silkBuilds == 1,
    "Turning off group voice must upload the original file directly in both QQ group adapters.");
await (Task)present.Invoke(fileHandler,
    [source with { Channel = new Channel("user", ChannelType.Direct) }, media, false, CancellationToken.None])!;
Check(voiceSends == 2 && silkBuilds == 2 && uploads.Count == 2, "The group option must not affect direct messages.");
Console.WriteLine("PASS: NetEase group voice preference, original MP3 replies, scene isolation, missing cache and unload.");

static MessageEvent Message(string text, string group = "g", string instance = "one") => new()
{
    Platform = "qq", InstanceId = instance, SelfId = "bot", MessageId = "incoming",
    Channel = Channel.Group(group), Sender = new User("user"), Segments = [new TextSegment(text)]
};
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
public class TestProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Call { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Call(method!, args);
}
