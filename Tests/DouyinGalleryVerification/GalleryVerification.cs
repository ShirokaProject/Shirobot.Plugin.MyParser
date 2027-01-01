using System.Reflection;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class GalleryVerification
{
    internal static async Task RunAsync()
    {
        foreach (var scenario in new[] { "single-static", "single-no-music", "multiple-static", "live", "live-mux-failure", "live-without-thumbnail", "live-short", "live-no-music", "mixed", "disabled" })
        {
            var services = DispatchProxy.Create<IProviderHostServices, GalleryHost>();
            var host = (GalleryHost)services;
            host.FailMux = scenario == "live-mux-failure";
            host.MissingThumbnail = scenario == "live-without-thumbnail";
            var messages = DispatchProxy.Create<IMessageContext, GalleryMessages>();
            var bot = DispatchProxy.Create<IBotContext, GalleryBot>();
            ((GalleryBot)bot).Messages = messages;
            var imageCount = scenario is "multiple-static" or "mixed" ? 3 : 1;
            var live = scenario.StartsWith("live") || scenario is "mixed" or "disabled";
            var media = new ParsedMedia
            {
                ProviderId = "douyin", ProviderName = "抖音", MediaId = "gallery-test", Kind = ParsedMediaKind.Gallery, CoverUrl = "https://example.com/cover.jpg",
                Assets = Enumerable.Range(0, imageCount).Select(index => new MediaAsset { Kind = MediaAssetKind.Image, Url = $"https://example.com/{index}.jpg" })
                    .Concat(scenario is "live-no-music" or "single-no-music" ? Array.Empty<MediaAsset>() : [new MediaAsset { Kind = MediaAssetKind.Audio, Url = "https://example.com/music.mp3" }]).ToArray(),
                Attributes = live ? new Dictionary<string, string> { ["gallery_live_photo_0"] = "https://example.com/live.mp4", ["gallery_clip_type_0"] = scenario == "live-short" ? "4" : "1" } : new Dictionary<string, string>(),
            };
            var type = typeof(MyParser.Provider.Douyin.Parsing.DouyinParser).Assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
            var card = new GalleryCard();
            var handler = Activator.CreateInstance(type, [new ProviderMessageHandlerContext(bot,
                new PluginConfig { SendCoverImages = true, EnableSilkEncoding = false, SendVideoSegment = scenario != "disabled" },
                 new GalleryProvider(), services, card) { Module = new MyParser.Provider.Douyin.DouyinProviderModule() }])!;
            var source = new MessageEvent { Platform = "qq", InstanceId = "test", Channel = new Channel("group", ChannelType.Group),
                MessageId = "source", Sender = new User("tester"), Segments = [] };
            await ((Task)type.GetMethod("PresentAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(handler, [source, media, false, CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(5));
            if (host.StillConversions != 0) throw new Exception("Static images were converted to video.");
            if (live && scenario != "disabled")
            {
                var request = host.LivePhotoRequest ?? throw new Exception("Live Photo was not sent to the renderer: " + scenario);
                if (request.LoopCount != (scenario == "live-short" ? 1 : 3)) throw new Exception("Incorrect Live Photo loop count: " + scenario);
                if (request.MotionVideoPath != GalleryHost.LivePath ||
                    request.KeyPhotoPath != (host.MissingThumbnail ? null : GalleryHost.ImagePath) ||
                    request.BackgroundAudioPath != (scenario == "live-no-music" ? null : GalleryHost.MusicPath))
                    throw new Exception("Incorrect Live Photo resources: " + scenario);
                if (host.LiveDownloads != 1 || host.VideoBuilds != 1) throw new Exception("Live Photo lost its dynamic video.");
                if (scenario == "live-mux-failure" && host.BuiltVideoPath != GalleryHost.LivePath) throw new Exception("Mux failure discarded the dynamic video.");
            }
            else if (host.LiveDownloads != 0 || host.VideoBuilds != 0) throw new Exception("Static/disabled gallery downloaded a video.");
            var needsVoice = scenario is "single-static" or "multiple-static" or "live-mux-failure" or "mixed" or "disabled";
            if (host.Voices != (needsVoice ? 1 : 0)) throw new Exception("Incorrect separate gallery voice delivery: " + scenario);
            if (card.MainRenders != (scenario is "single-static" or "single-no-music" or "disabled" ? 0 : 1)) throw new Exception("Incorrect gallery cover rendering: " + scenario);
            if (scenario is "single-static" or "single-no-music" && host.ImagesSent != 1) throw new Exception("Single static picture was not sent as an image.");
            if (imageCount > 1 && (host.ForwardAttempts != 1 || host.Forward is null))
                throw new Exception("Multiple pictures lost their gallery forwarding.");
        }
        Console.WriteLine("Static gallery image/voice, Live Photo, mux fallback, missing-thumbnail and disabled-video verification passed.");
    }
}

internal sealed class GalleryProvider : IParseProvider
{
    public string Id => "douyin";
    public string Name => "抖音";
    public bool CanHandle(string text) => true;
    public Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

public class GalleryHost : DispatchProxy
{
    internal static readonly string LivePath = Path.Combine(Path.GetTempPath(), "live.mp4");
    internal static readonly string ImagePath = Path.Combine(Path.GetTempPath(), "image.jpg");
    internal static readonly string MusicPath = Path.Combine(Path.GetTempPath(), "music.mp3");
    public ProviderLivePhotoVideoRequest? LivePhotoRequest { get; private set; }
    public bool FailMux { get; set; }
    public bool MissingThumbnail { get; set; }
    public int StillConversions { get; private set; }
    public int LiveDownloads { get; private set; }
    public int VideoBuilds { get; private set; }
    public int Voices { get; private set; }
    public int AudioDownloads { get; private set; }
    public int SilkBuilds { get; private set; }
    public int ImagesSent { get; private set; }
    public int ImageBuilds { get; private set; }
    public ProviderImageBuildRequest? LastImageRequest { get; private set; }
    public int ForwardAttempts { get; private set; }
    public int StandaloneSegmentSends { get; private set; }
    public List<string> Sends { get; } = [];
    public List<string> AudioUris { get; } = [];
    public bool RejectForward { get; set; }
    public QOutgoingForward? Forward { get; private set; }
    public string? BuiltVideoPath { get; private set; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "BuildProviderImageAsync":
                ImageBuilds++;
                LastImageRequest = (ProviderImageBuildRequest)args![0]!;
                return Task.FromResult(new ProviderImageBuildResult(MissingThumbnail ? "" : "base64://image", MissingThumbnail ? null : ImagePath));
            case "DownloadProviderAudioAsync":
                AudioDownloads++;
                return Task.FromResult((new Uri(MusicPath).AbsoluteUri, MusicPath));
            case "DownloadProviderVideoAsync": LiveDownloads++; return Task.FromResult((new Uri(LivePath).AbsoluteUri, LivePath));
            case "BuildSilkRecordVariantsAsync":
                SilkBuilds++;
                return Task.FromResult<IReadOnlyList<ProviderRecordVariant>>([new("silk", "Silk", "test", Path.ChangeExtension(MusicPath, ".silk"), 24000)]);
            case "BuildLivePhotoVideoAsync":
                LivePhotoRequest = (ProviderLivePhotoVideoRequest)args![1]!;
                return FailMux ? Task.FromException<string>(new IOException("mux-failed")) : Task.FromResult(Path.Combine(Path.GetTempPath(), "merged.mp4"));
            case "CreateStillImageVideoWithAudioAsync": StillConversions++; throw new Exception("Unexpected static video conversion.");
            case "BuildLocalVideoSegmentAsync":
                VideoBuilds++; BuiltVideoPath = ((ProviderLocalVideoSegmentRequest)args![1]!).LocalPath;
                return Task.FromResult(new ProviderLocalVideoSegmentResult(new VideoSegment("file:///tmp/live.mp4"), "file", "file:///tmp/live.mp4", 1, false));
            case "BuildRecordUriAsync": return Task.FromResult(new Uri((string)args![0]!).AbsoluteUri);
            case "SendImageAsync":
                ImagesSent++;
                var image = (ImageSegment)args![1]!;
                Sends.Add(image.Uri);
                return Task.FromResult(new SentMessage(image.Uri.StartsWith("base64://article", StringComparison.Ordinal)
                    ? $"article-{ImagesSent}" : "sent"));
            case "SendSegmentsAsync":
                var segments = (IReadOnlyList<MessageSegment>)args![1]!;
                if (segments is [RawSegment { Payload: QOutgoingForward forward }])
                {
                    ForwardAttempts++;
                    Sends.Add("forward");
                    if (RejectForward) return Task.FromResult(new SentMessage("") { IsSuccess = false });
                    Forward = forward;
                }
                else StandaloneSegmentSends++;
                foreach (var audio in segments.OfType<AudioSegment>())
                {
                    AudioUris.Add(audio.Uri);
                    Sends.Add("audio");
                }
                Voices += segments.OfType<AudioSegment>().Count(); ImagesSent += segments.OfType<ImageSegment>().Count();
                return Task.FromResult(new SentMessage("sent"));
        }
        if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
        throw new InvalidOperationException("Unexpected gallery operation: " + method.Name);
    }
}
public class GalleryBot : DispatchProxy
{
    public IMessageContext Messages { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name == "get_Message" ? Messages : throw new NotSupportedException();
}
public class GalleryMessages : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "GetMessageCapabilities")
            return new MessageCapabilities
            {
                NativeFeatures = MessageFeatures.Raw | MessageFeatures.Image | MessageFeatures.Audio | MessageFeatures.Video,
            };
        throw new InvalidOperationException("Unexpected message operation: " + method.Name);
    }
}

internal sealed class GalleryCard : IProviderMediaCardRenderer
{
    public int MainRenders { get; private set; }
    public Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default)
    {
        if (purpose == ProviderCardPurpose.Main) MainRenders++;
        return Task.FromResult<string?>("base64://cover");
    }
}
