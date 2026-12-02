using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class FileDeliveryVerification
{
    public static async Task RunAsync(string audio, MessageEvent reply)
    {
        var advertisedFeatures = MessageFeatures.File;
        var messageId = "file-message";
        var fileMessages = 0;
        var groupUploads = 0;
        var payload = "base64://" + Convert.ToBase64String(File.ReadAllBytes(audio));
        var messages = SoundReplyProxy.Create<IMessageContext>((method, args) =>
        {
            if (method == "GetMessageCapabilities") return new MessageCapabilities { NativeFeatures = advertisedFeatures };
            if (method == "ReplyAsync" && ReferenceEquals(args[0], reply)
                && ((IReadOnlyList<MessageSegment>)args[1]!).Single() is FileSegment file
                && file.Uri == payload && file.FileName == Path.GetFileName(audio) && file.FileSize == new FileInfo(audio).Length)
            {
                fileMessages++;
                return Task.FromResult(new SentMessage(messageId));
            }
            throw new InvalidOperationException(method);
        });
        var nativeFileApi = SoundReplyProxy.Create<IQFileApi>((method, args) =>
        {
            if (method != "UploadGroupFileAsync" || (string?)args[0] != reply.Channel.Id
                || (string?)args[1] != payload || (string?)args[2] != Path.GetFileName(audio))
                throw new InvalidOperationException(method);
            groupUploads++;
            return Task.FromResult("group-upload");
        });
        var hostType = typeof(MyParserPlugin).Assembly.GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!;
        var config = new PluginConfig();

        using (var native = MakeHost(nativeFileApi))
        {
            var result = await UploadAsync(native);
            if (!result.Contains("FileId=group-upload", StringComparison.Ordinal) || groupUploads != 1 || fileMessages != 0)
                throw new Exception("The QQ group-file API must remain the preferred upload path.");
        }
        using (var generic = MakeHost(null))
        {
            var result = await UploadAsync(generic);
            if (!result.Contains("MessageId=file-message", StringComparison.Ordinal) || groupUploads != 1 || fileMessages != 1)
                throw new Exception("An adapter without IQFileApi must use a file message when supported.");
            messageId = "";
            await ExpectFailureAsync<InvalidOperationException>(generic);
            advertisedFeatures = MessageFeatures.Text;
            await ExpectFailureAsync<NotSupportedException>(generic);
            if (fileMessages != 2) throw new Exception("An adapter without file support must not be sent a file message.");
        }
        Console.WriteLine("File delivery: group uploads stay preferred; file messages are supported without IQFileApi and require a message ID.");

        IDisposable MakeHost(IQFileApi? fileApi)
        {
            var context = SoundReplyProxy.Create<IBotContext>((method, _) => method switch
            {
                "get_Message" => messages,
                "GetAdapterExtension" => fileApi,
                _ => throw new InvalidOperationException(method),
            });
            return (IDisposable)Activator.CreateInstance(hostType, context, config)!;
        }

        Task<string> UploadAsync(IDisposable host) =>
            ((IProviderHostServices)host).UploadLocalFileAsync(config, reply, audio, "抖音", "test", preferBase64: true);

        async Task ExpectFailureAsync<T>(IDisposable host) where T : Exception
        {
            try { await UploadAsync(host); }
            catch (T) { return; }
            throw new Exception($"Expected {typeof(T).Name} from file delivery.");
        }
    }
}
