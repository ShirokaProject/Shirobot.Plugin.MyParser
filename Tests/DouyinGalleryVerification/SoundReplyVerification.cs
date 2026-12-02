using System.Reflection;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class SoundReplyVerification
{
    public static async Task RunAsync()
    {
        var audio = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.m4a");
        File.WriteAllBytes(audio, [1, 2, 3]);
        try
        {
            ReplyMessageHandler? onReply = null;
            var calls = new List<string>();
            var messages = SoundReplyProxy.Create<IMessageContext>((method, args) => method switch
            {
                "GetMessageCapabilities" => null,
                "SubscribeReply" when ((MessageReference)args[0]!).MessageId == "voice" =>
                    Capture((ReplyMessageHandler)args[2]!),
                _ => throw new InvalidOperationException(method),
            });
            var context = SoundReplyProxy.Create<IBotContext>((method, _) => method == "get_Message"
                ? messages : throw new InvalidOperationException(method));
            var host = SoundReplyProxy.Create<IProviderHostServices>((method, args) =>
            {
                calls.Add(method);
                return method switch
                {
                    "BuildRecordUriAsync" => Task.FromResult(new Uri(audio).AbsoluteUri),
                    "SendSegmentsAsync" when ((IReadOnlyList<MessageSegment>)args[1]!).Single() is AudioSegment =>
                        Task.FromResult(new SentMessage("voice")),
                    "BuildProviderImageAsync" => Task.FromResult(new ProviderImageBuildResult("https://example.test/cover", audio)),
                    "CreateStillImageVideoWithAudioAsync" when (string?)args[2] == audio => Task.FromResult(audio + ".mp4"),
                    "UploadLocalFileAsync" when ((MessageEvent)args[1]!).MessageId == "reply"
                        && (string?)args[2] == audio => Task.FromResult("original audio"),
                    "UploadLocalVideoFileAsync" when ((MessageEvent)args[1]!).MessageId == "reply"
                        && (string?)args[2] == audio + ".mp4" => Task.FromResult("group file"),
                    _ => throw new InvalidOperationException(method),
                };
            });
            var config = new PluginConfig { EnableSilkEncoding = false, SendVideoSegment = true, UploadVideoAsFile = false };
            var type = typeof(MyParserPlugin).Assembly.GetType(
                "Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
            var handler = Activator.CreateInstance(type, new ProviderMessageHandlerContext(context, config, null!, host))!;
            var sendTrack = type.GetMethod("SendTrackAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var media = new ParsedMedia
            {
                ProviderId = "douyin", ProviderName = "抖音", MediaId = "test", Kind = ParsedMediaKind.Track,
                CoverUrl = "https://example.test/cover", Assets = [new MediaAsset { Kind = MediaAssetKind.Audio, Url = "https://example.test/audio" }],
            };
            if (!await (Task<bool>)sendTrack.Invoke(handler, [Message("source", ""), media, CancellationToken.None, audio, null, null])!
                || onReply is null || !calls.SequenceEqual(["BuildRecordUriAsync", "SendSegmentsAsync"]))
                throw new Exception("A standalone Douyin sound must send voice first without creating or uploading video.");

            await onReply(Message("reply", "dl"));
            if (calls.Count != 2) throw new Exception("An unrelated keyword must not trigger a file upload.");
            await onReply(Message("reply", " MP4 ", ChannelType.Direct));
            if (calls.Count != 2) throw new Exception("An MP4 reply from another channel must not trigger a group upload.");
            await onReply(Message("reply", " MP3 "));
            if (!calls.SequenceEqual(["BuildRecordUriAsync", "SendSegmentsAsync", "UploadLocalFileAsync"]))
                throw new Exception("An MP3 reply must upload the original audio unchanged, including its M4A extension.");
            await onReply(Message("reply", " MP4 "));
            if (!calls.SequenceEqual(["BuildRecordUriAsync", "SendSegmentsAsync", "UploadLocalFileAsync", "BuildProviderImageAsync",
                    "CreateStillImageVideoWithAudioAsync", "UploadLocalVideoFileAsync"]))
                throw new Exception("An MP4 reply must generate and upload exactly one group file, not a video message.");
            Console.WriteLine("Douyin sound: voice first, MP3 replies upload the original, MP4 replies upload one group file.");

            IReplySubscription Capture(ReplyMessageHandler callback)
            {
                onReply = callback;
                return SoundReplyProxy.Create<IReplySubscription>((_, _) => null);
            }
        }
        finally { File.Delete(audio); }
    }

    private static MessageEvent Message(string id, string text, ChannelType channel = ChannelType.Group) => new()
    {
        Platform = "qq", InstanceId = "one", SelfId = "bot", MessageId = id,
        Channel = new Channel("test", channel), Sender = new User("user"), Segments = [new TextSegment(text)],
    };
}

public class SoundReplyProxy : DispatchProxy
{
    private Func<string, object?[], object?> _invoke = null!;

    internal static T Create<T>(Func<string, object?[], object?> invoke) where T : class
    {
        var proxy = DispatchProxy.Create<T, SoundReplyProxy>();
        ((SoundReplyProxy)(object)proxy)._invoke = invoke;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) => _invoke(method!.Name, args ?? []);
}
