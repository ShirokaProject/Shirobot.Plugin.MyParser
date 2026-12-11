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
        var originalMp3 = Path.ChangeExtension(audio, ".mp3");
        File.WriteAllBytes(audio, [1, 2, 3]);
        try
        {
            File.WriteAllBytes(originalMp3, [4, 5, 6]);
            var replies = new Dictionary<string, ReplyMessageHandler>();
            var calls = new List<string>();
            var audioPath = audio;
            var voiceId = "voice";
            var messages = SoundReplyProxy.Create<IMessageContext>((method, args) => method switch
            {
                "GetMessageCapabilities" => null,
                "SubscribeReply" => Capture((MessageReference)args[0]!, (ReplyMessageHandler)args[2]!),
                _ => throw new InvalidOperationException(method),
            });
            var context = SoundReplyProxy.Create<IBotContext>((method, _) => method == "get_Message"
                ? messages : throw new InvalidOperationException(method));
            var host = SoundReplyProxy.Create<IProviderHostServices>((method, args) =>
            {
                if (method is not ("DownloadProviderAudioAsync" or "ReactAsync"))
                    calls.Add(method);
                return method switch
                {
                    "DownloadProviderAudioAsync" => Task.FromResult((new Uri(audioPath).AbsoluteUri, audioPath)),
                    "ReactAsync" => Task.CompletedTask,
                    "BuildRecordUriAsync" => Task.FromResult(new Uri(audio).AbsoluteUri),
                    "SendSegmentsAsync" when ((IReadOnlyList<MessageSegment>)args[1]!).Single() is AudioSegment =>
                        Task.FromResult(new SentMessage(voiceId)),
                    "SendImageAsync" => Task.FromResult(new SentMessage("card")),
                    "BuildProviderImageAsync" => Task.FromResult(new ProviderImageBuildResult("https://example.test/cover", audio)),
                    "CreateStillImageVideoWithAudioAsync" when (string?)args[2] == audio => Task.FromResult(audio + ".mp4"),
                    "UploadLocalFileAsync" when ((MessageEvent)args[1]!).MessageId == "reply"
                        && (string?)args[2] == audio => Task.FromResult("original audio"),
                    "UploadLocalFileAsync" when ((MessageEvent)args[1]!).MessageId == "card-reply"
                        && (string?)args[2] == originalMp3 => Task.FromResult("original MP3"),
                    "UploadLocalVideoFileAsync" when ((MessageEvent)args[1]!).MessageId == "reply"
                        && (string?)args[2] == audio + ".mp4" => Task.FromResult("group file"),
                    _ => throw new InvalidOperationException(method),
                };
            });
            var config = new PluginConfig { EnableSilkEncoding = false, SendCoverImages = false, SendVideoSegment = true, UploadVideoAsFile = false };
            var type = typeof(MyParserPlugin).Assembly.GetType(
                "Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
            var renderer = SoundReplyProxy.Create<IProviderMediaCardRenderer>((method, _) => method == "RenderAsync"
                ? Task.FromResult<string?>("https://example.test/card") : throw new InvalidOperationException(method));
            using var handler = (IDisposable)Activator.CreateInstance(type,
                new ProviderMessageHandlerContext(context, config, new GalleryProvider(), host, renderer)
                {
                    Module = new MyParser.Provider.Douyin.DouyinProviderModule(),
                })!;
            var present = type.GetMethod("PresentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var media = new ParsedMedia
            {
                ProviderId = "douyin", ProviderName = "抖音", MediaId = "test", Kind = ParsedMediaKind.Track,
                CoverUrl = "https://example.test/cover", Assets = [new MediaAsset { Kind = MediaAssetKind.Audio, Url = "https://example.test/audio" }],
            };
            await (Task)present.Invoke(handler, [Message("source", ""), media, false, CancellationToken.None])!;
            if (!replies.TryGetValue("voice", out var onReply) || !calls.SequenceEqual(["BuildRecordUriAsync", "SendSegmentsAsync"]))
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
            calls.Clear();
            config.SendCoverImages = true;
            audioPath = originalMp3;
            voiceId = "second-voice";
            await (Task)present.Invoke(handler, [Message("source", ""), media, false, CancellationToken.None])!;
            if (!replies.TryGetValue("card", out var onCardReply))
                throw new Exception("The Douyin music card must register file replies on its own message ID.");
            await onCardReply(Message("card-reply", "mp3"));
            if (!calls.SequenceEqual(["SendImageAsync", "BuildRecordUriAsync", "SendSegmentsAsync", "UploadLocalFileAsync"]))
                throw new Exception("Replying mp3 to the card must upload the original MP3 without generating a video.");
            Console.WriteLine("Douyin sound: MP3 replies to the card or voice upload the original; MP4 replies upload one group file.");
            await FileDeliveryVerification.RunAsync(audio, Message("reply", "mp3"));

            IReplySubscription Capture(MessageReference reference, ReplyMessageHandler callback)
            {
                replies.Add(reference.MessageId, callback);
                return SoundReplyProxy.Create<IReplySubscription>((_, _) => null);
            }
        }
        finally
        {
            File.Delete(audio);
            File.Delete(originalMp3);
        }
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
