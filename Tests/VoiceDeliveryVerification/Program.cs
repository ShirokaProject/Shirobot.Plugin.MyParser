using System.Reflection;
using System.Text;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

var assembly = typeof(MyParserPlugin).Assembly;
var senderType = assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.VoiceFallbackSender", true)!;
var packageType = assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.VoicePackage", true)!;
var services = DispatchProxy.Create<IProviderHostServices, VoiceHost>();
var probe = (VoiceHost)services;
var config = new PluginConfig { EnableSilkEncoding = false };
var sender = Activator.CreateInstance(senderType, [null, services, config])!;
var callbacks = new List<string>();
var package = Activator.CreateInstance(packageType,
    ["test", "test", "voice", "original.wav", "voice", null, (Action<string>)callbacks.Add])!;
foreach (var platform in new[] { "qq-official", "QQ-OFFICIAL", "qq", "telegram" })
{
    probe.Reset();
    callbacks.Clear();
    var message = new MessageEvent { Platform = platform, MessageId = "source", Sender = new User("user"),
        Channel = Channel.Group("group"), Segments = [] };
    var official = platform.Equals("qq-official", StringComparison.OrdinalIgnoreCase);
    Check((bool)senderType.GetMethod("NeedsSilk")!.Invoke(sender, [message, false])! == official, "Incorrect encoding policy.");
    var result = await Send(message, CancellationToken.None);
    Check(result == (official ? "Silk" : "Original"), "Unexpected delivery level.");
    Check(probe.Request?.MaxSegmentSeconds == (official ? 300 : null), "Missing official QQ segment bound.");
    Check(probe.OriginalUris == (official ? 0 : 1), "Official QQ attempted to upload the full track.");
    Check(probe.Sends == (official ? 2 : 1) && callbacks.Count == probe.Sends, "Segment callbacks were lost.");
}
probe.Reset();
probe.FailEncoding = true;
var officialMessage = new MessageEvent { Platform = "qq-official", MessageId = "source", Sender = new User("user"),
    Channel = Channel.Group("group"), Segments = [] };
Check(await Send(officialMessage, CancellationToken.None) == "File" && probe.Uploads == 1,
    "Encoding failure must fall back to the original file.");
probe.Reset();
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try { await Send(officialMessage, cancelled.Token); throw new Exception("Cancellation ignored."); }
    catch (OperationCanceledException) { }
    Check(probe.Uploads == 0 && probe.Sends == 0, "Cancellation must not upload a fallback.");
}
Console.WriteLine("PASS: official QQ segmentation policy, other platforms, per-segment callbacks, file fallback and cancellation.");

var directory = Path.Combine(Path.GetTempPath(), "myparser-voice-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var encoder = assembly.GetType("Shirobot.Plugin.MyParser.Downloading.SilkRecordEncoder", true)!.GetMethod("EncodeAsync")!;
    foreach (var seconds in new[] { 1, 300, 301, 601 })
    {
        var input = Path.Combine(directory, $"source-{seconds}.pcm");
        WritePcm(input, seconds);
        await using var pcm = File.OpenRead(input);
        var variants = await (Task<IReadOnlyList<ProviderRecordVariant>>)encoder
            .Invoke(null, [pcm, directory, $"voice-{seconds}", (int?)300, CancellationToken.None])!;
        Check(variants.Count == (seconds + 299) / 300, "Expected one SILK file per segment.");
        Check(variants.All(variant => variant.SilkRate == 35000), "Expected the 35 kbps Tencent SILK profile.");
        var packets = variants.Select(variant => CountPackets(variant.Path)).ToArray();
        Check(packets.All(count => count is > 0 and <= 15000), "A segment exceeds 300 seconds.");
        Check(packets.Sum() == seconds * 50, "Encoded audio was lost or duplicated at segment boundaries.");
    }
    Console.WriteLine("PASS: real PCM-to-SILK encoding at 1/300/301/601 seconds; every segment <=300s with complete audio.");
}
finally
{
    Directory.Delete(directory, true);
}

var cardSenderType = assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.QqMusicCardSender", true)!;
var resolvePlatform = cardSenderType.GetMethod("ResolvePlatform", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
var defaultPlatform = ((long AppId, string AppName, string AppSign))resolvePlatform.Invoke(null, [new PluginConfig()])!;
Check(defaultPlatform == (100495085L, "com.netease.cloudmusic", "da6b069da1e2982db3e386233f68d76d"), "Default music card platform mismatch.");
var customPlatform = ((long AppId, string AppName, string AppSign))resolvePlatform.Invoke(null, [new PluginConfig
{
    MusicCardSignPlatform = " 1101079856 / com.tencent.qqmusic / custom-sign ",
}])!;
Check(customPlatform == (1101079856L, "com.tencent.qqmusic", "custom-sign"), "Custom music card platform mismatch.");
foreach (var invalidPlatform in new[] { "100495085/only-two", "1/a/b/c", "abc/app/sign", "0/app/sign", "-5/app/sign", "100495085//sign", "100495085/app/" })
{
    try
    {
        resolvePlatform.Invoke(null, [new PluginConfig { MusicCardSignPlatform = invalidPlatform }]);
        throw new Exception($"Invalid platform '{invalidPlatform}' was accepted.");
    }
    catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
}
Console.WriteLine("PASS: QQ music card platform defaults, appid/appname/appsign parsing, and validation.");

async Task<string> Send(MessageEvent message, CancellationToken token)
{
    var task = (Task)senderType.GetMethod("SendAsync")!.Invoke(sender, [message, package, token, false])!;
    await task;
    return task.GetType().GetProperty("Result")!.GetValue(task)!.ToString()!;
}
static void WritePcm(string path, int seconds)
{
    const int rate = 24000;
    var samples = rate * seconds;
    using var writer = new BinaryWriter(File.Create(path));
    for (var i = 0; i < samples; i++) writer.Write((short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 1200));
}
static int CountPackets(string path)
{
    using var reader = new BinaryReader(File.OpenRead(path));
    Check(reader.ReadByte() == 2 && Encoding.ASCII.GetString(reader.ReadBytes(9)) == "#!SILK_V3", "Invalid Tencent SILK header.");
    var count = 0;
    while (reader.BaseStream.Position < reader.BaseStream.Length)
    {
        var size = reader.ReadInt16();
        if (size == -1) break;
        Check(size >= 0 && reader.ReadBytes(size).Length == size, "Truncated SILK packet.");
        count++;
    }
    return count;
}
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

public class VoiceHost : DispatchProxy
{
    public ProviderRecordBuildRequest? Request;
    public int OriginalUris, Sends, Uploads;
    public bool FailEncoding;
    public void Reset() { Request = null; OriginalUris = Sends = Uploads = 0; FailEncoding = false; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "BuildSilkRecordVariantsAsync":
                ((CancellationToken)args![2]!).ThrowIfCancellationRequested();
                Request = (ProviderRecordBuildRequest)args[1]!;
                if (FailEncoding) return Task.FromException<IReadOnlyList<ProviderRecordVariant>>(new IOException("encoding failed"));
                return Task.FromResult<IReadOnlyList<ProviderRecordVariant>>([
                    new("one", "one", "", "part-1.silk", 35000), new("two", "two", "", "part-2.silk", 35000)]);
            case "BuildRecordUriAsync":
                var path = (string)args![0]!;
                if (path == "original.wav") OriginalUris++;
                return Task.FromResult("file:///" + path);
            case "SendSegmentsAsync":
                Sends++;
                return Task.FromResult(new SentMessage("sent-" + Sends));
            case "UploadLocalFileAsync":
                Uploads++;
                return Task.FromResult("uploaded");
            default: throw new NotSupportedException(method.Name);
        }
    }
}
