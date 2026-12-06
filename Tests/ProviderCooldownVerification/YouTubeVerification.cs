using System.Reflection;
using System.Net;
using MyParser.Provider.YouTube;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;
using YoutubeExplode.Common;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.ClosedCaptions;
using YoutubeExplode.Videos.Streams;
using ShiroBot.SDK.Plugin;

internal static class YouTubeVerification
{
    private const string Id = "jNQXAC9IVRw";
    private static readonly Type ProviderType = typeof(YouTubeProviderModule).Assembly
        .GetType("MyParser.Provider.YouTube.YouTubeParseProvider", true)!;

    public static async Task VerifyAsync()
    {
        Links_AcceptSupportedFormsAndRejectUntrustedHosts();
        AdaptiveStreams_PreserveMetadataAndSelectCompatibleTracks();
        H264Only_DoesNotRequireAv1();
        MuxedOnly_DoesNotRequestAudioMerge();
        UnsupportedTracks_DoNotProduceSilentVideo();
        await Cancellation_ReachesHttpRequestAsync();
        await UnsetProxy_UsesSystemProxyAsync();
        Console.WriteLine("YouTube verification passed (7 cases).");
    }

    private static void Links_AcceptSupportedFormsAndRejectUntrustedHosts()
    {
        var provider = new YouTubeProviderModule().CreateProviders(new PluginConfig()).Single();
        foreach (var link in new[]
        {
            $"https://www.youtube.com/watch?v={Id}&t=3", $"https://youtu.be/{Id}?si=share",
            $"https://m.youtube.com/shorts/{Id}", $"https://www.youtube.com/embed/{Id}",
            $"https://youtube.com/live/{Id}",
        }) Check(provider.CanHandle(link), "Supported YouTube link rejected: " + link);
        foreach (var link in new[]
        {
            $"https://youtube.com.evil.example/watch?v={Id}", $"https://evil.example/?v={Id}",
            "https://youtube.com/watch?v=invalid", "https://youtube.com/playlist?list=PL123",
        }) Check(!provider.CanHandle(link), "Untrusted host or invalid video accepted: " + link);
    }

    private static void AdaptiveStreams_PreserveMetadataAndSelectCompatibleTracks()
    {
        var en = new Language("en", "English");
        var es = new Language("es", "Spanish");
        var media = Convert(
            VideoStream("av1-2160", "av01.0.08M.08", 2160),
            VideoStream("av1-1080", "av01.0.08M.08", 1080),
            VideoStream("h264-1080", "avc1.640028", 1080),
            VideoStream("vp9-4320", "vp09", 4320, Container.WebM),
            AudioStream("dub", 256000, es, false), AudioStream("original-low", 64000, en, true),
            AudioStream("original", 128000, en, true),
            new AudioOnlyStreamInfo("https://example.com/opus", Container.WebM, new FileSize(1000),
                new Bitrate(300000), "opus", en, true));
        Check(media.ProviderId == "youtube" && media.MediaId == Id && media.Kind == ParsedMediaKind.Video
              && media.SourceUrl == $"https://www.youtube.com/watch?v={Id}"
              && media.Title == "Fixture video" && media.Description == "Fixture description"
              && media.AuthorName == "Fixture author" && media.AuthorId == "UC_x5XG1OV2P6uZZ5FSM9Ttw"
              && media.CoverUrl == "https://example.com/large.jpg"
              && media.Attributes["duration_seconds"] == "19" && media.Attributes["views"] == "1234"
              && media.Attributes["likes"] == "56", "Video metadata was lost during adaptation.");
        Check(media.Assets.Where(a => a.Kind == MediaAssetKind.Video).Select(a => a.Url)
                .SequenceEqual(new[] { "https://example.com/av1-2160", "https://example.com/h264-1080", "https://example.com/av1-1080" }),
            "Video selection must keep quality fallback, prefer H.264 at equal resolution, and exclude WebM.");
        Check(media.Assets.Where(a => a.Kind == MediaAssetKind.Audio).Select(a => a.Url)
                .SequenceEqual(new[] { "https://example.com/original", "https://example.com/original-low" }),
            "Audio selection must prefer the default language and keep size fallback in that language.");
        var first = media.Assets[0];
        Check(first.Height == 2160 && first.Width == 3840 && first.FrameRate == 30 && first.Codec == "AV1"
              && first.QualityId == 2160 && media.Assets[1].Codec == "H.264"
              && media.Assets.All(a => a.CacheKey == $"youtube:{Id}" && a.RequestHeaders.ContainsKey("User-Agent")),
            "Download and stream quality metadata must survive adaptation.");
    }

    private static void H264Only_DoesNotRequireAv1()
    {
        var media = Convert(VideoStream("h264", "avc1.640028", 1080), AudioStream("aac"));
        Check(media.Assets.Count == 2 && media.Assets[0].Codec == "H.264" && media.Assets[1].Codec == "AAC",
            "Videos without AV1 must still download as H.264 + AAC.");
    }

    private static void MuxedOnly_DoesNotRequestAudioMerge()
    {
        foreach (var extra in new IStreamInfo[][] { [], [VideoStream("silent", "avc1.640028", 1080)], [AudioStream("aac")] })
        {
            var muxed = new MuxedStreamInfo("https://example.com/combined", Container.Mp4, new FileSize(1000),
                new Bitrate(500000), "mp4a.40.2", null, null, "avc1.42001E", new VideoQuality(360, 30), new Resolution(640, 360));
            var media = Convert(extra.Append(muxed).ToArray());
            Check(media.Assets.Count == 1 && media.Assets[0].Kind == MediaAssetKind.Video
                  && media.Assets[0].Url == muxed.Url, "Combined streams must bypass merging, even if one adaptive track is missing.");
        }
    }

    private static void UnsupportedTracks_DoNotProduceSilentVideo()
    {
        foreach (var streams in new IStreamInfo[][]
        {
            [], [VideoStream("silent", "avc1.640028", 1080)],
            [VideoStream("vp9", "vp09", 1080, Container.WebM), AudioStream("aac")],
        })
        {
            try { Convert(streams); }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException error
                                                       && error.Message.Contains("MP4", StringComparison.Ordinal)) { continue; }
            throw new InvalidOperationException("Unsupported or incomplete tracks must not be sent as a playable video.");
        }
    }

    private static async Task Cancellation_ReachesHttpRequestAsync()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        using var http = new HttpClient(new CancelHandler(token =>
        {
            calls++;
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
        }));
        var provider = (IParseProvider)Activator.CreateInstance(ProviderType, [new PluginConfig(), http])!;
        try { await provider.ParseAsync($"https://youtu.be/{Id}", cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested && calls == 1) { return; }
        throw new InvalidOperationException("Cancellation must reach YoutubeExplode HTTP instead of leaving requests running.");
    }

    public static async Task VerifyLiveAsync(string url)
    {
        var provider = new YouTubeProviderModule().CreateProviders(new PluginConfig { RequestTimeoutSeconds = 45 }).Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var media = await provider.ParseAsync(url, timeout.Token);
        Check(media.Assets.Any(a => a.Kind == MediaAssetKind.Video) && !string.IsNullOrWhiteSpace(media.Title),
            "Live parsing did not produce metadata and video streams.");
        Console.WriteLine($"Live YouTube: id={media.MediaId}, title={media.Title}, video={media.Assets.Count(a => a.Kind == MediaAssetKind.Video)}, audio={media.Assets.Count(a => a.Kind == MediaAssetKind.Audio)}");
    }

    private static async Task UnsetProxy_UsesSystemProxyAsync()
    {
        var previous = HttpClient.DefaultProxy;
        var proxy = new ObservedProxy();
        HttpClient.DefaultProxy = proxy;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var provider = new YouTubeProviderModule().CreateProviders(new PluginConfig { HttpProxy = "" }).Single();
            try { await provider.ParseAsync($"https://youtu.be/{Id}", timeout.Token); }
            catch (HttpRequestException) when (proxy.Host == "www.youtube.com") { return; }
            throw new InvalidOperationException("An unset plugin proxy must use the host system proxy.");
        }
        finally { HttpClient.DefaultProxy = previous; }
    }

    public static async Task VerifyLiveDownloadAsync(string url, string outputDirectory)
    {
        var config = new PluginConfig { RequestTimeoutSeconds = 60, MaxVideoDownloadMegabytes = 32, LogDownloadProgress = false };
        var provider = new YouTubeProviderModule().CreateProviders(config).Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var media = await provider.ParseAsync(url, timeout.Token);
        var root = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(root);
        var runtime = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!;
        var factory = runtime.GetProperty("TemporaryDirectoryFactory")!;
        var previous = factory.GetValue(null);
        factory.SetValue(null, (Func<TemporaryDirectory>)(() =>
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TemporaryDirectory(path, DateTimeOffset.UtcNow.AddHours(1));
        }));
        try
        {
            var serviceType = ProviderType.Assembly.GetType("Shirobot.Plugin.MyParser.Downloading.ProviderDownloadService", true)!;
            var service = Activator.CreateInstance(serviceType)!;
            var videos = media.Assets.Where(a => a.Kind == MediaAssetKind.Video).ToArray();
            var audios = media.Assets.Where(a => a.Kind == MediaAssetKind.Audio).ToArray();
            object request;
            string method;
            if (audios.Length > 0)
            {
                method = "DownloadMuxedProviderVideoAsync";
                request = new ProviderMuxedVideoDownloadRequest("youtube", "YouTube", media.MediaId,
                    "youtube-live:" + media.MediaId, media.Title, "", videos.Select(ToStream).ToArray(),
                    audios.Select(ToStream).ToArray(), CreateRequest);
            }
            else
            {
                method = "DownloadProviderVideoAsync";
                request = new ProviderVideoDownloadRequest("youtube", "YouTube", media.MediaId,
                    "youtube-live:" + media.MediaId, videos.Select(a => a.Url).ToArray(), "", "youtube", "mp4", CreateRequest);
            }
            var result = await (Task<(string FileUri, string LocalPath)>)serviceType.GetMethod(method)!
                .Invoke(service, [config, request, timeout.Token])!;
            var sharp = ProviderType.Assembly.GetType("Shirobot.Plugin.MyParser.Downloading.SharpMp4MediaService", true)!;
            sharp.GetMethod("Validate")!.Invoke(null, [result.LocalPath]);
            Check((bool)sharp.GetMethod("HasEmbeddedAudio")!.Invoke(null, [result.LocalPath])!, "Downloaded MP4 has no audio.");
            if (audios.Length > 0)
            {
                // Verify the managed merger directly, so an installed FFmpeg cannot hide a failure.
                var videoPath = Directory.GetFiles(root, "*_video.m4s", SearchOption.AllDirectories).Single();
                var audioPath = Directory.GetFiles(root, "*_audio.m4s", SearchOption.AllDirectories).Single();
                var managed = Path.Combine(root, "managed-merge.mp4");
                sharp.GetMethod("Mux")!.Invoke(null, [videoPath, audioPath, managed]);
                sharp.GetMethod("Validate")!.Invoke(null, [managed]);
                Check((bool)sharp.GetMethod("HasEmbeddedAudio")!.Invoke(null, [managed])!, "Managed MP4 merge lost audio.");
            }
            Console.WriteLine($"Live YouTube download passed: id={media.MediaId}, bytes={new FileInfo(result.LocalPath).Length}, path={result.LocalPath}");

            HttpRequestMessage CreateRequest(HttpMethod verb, string streamUrl, string? range)
            {
                var request = new HttpRequestMessage(verb, streamUrl);
                foreach (var (key, value) in videos[0].RequestHeaders) request.Headers.TryAddWithoutValidation(key, value);
                if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
                return request;
            }
        }
        finally { factory.SetValue(null, previous); }

        static ProviderMuxedMediaStream ToStream(MediaAsset asset) =>
            new(asset.QualityId.ToString(), asset.Url, asset.BackupUrls, asset.QualityId, asset.Label!,
                asset.Width, asset.Height, asset.FrameRate, asset.Codec, asset.Kind == MediaAssetKind.Audio);
    }

    private static ParsedMedia Convert(params IStreamInfo[] streams) =>
        (ParsedMedia)ProviderType.GetMethod("CreateMedia", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
        [new Video(Id, "Fixture video", new Author("UC_x5XG1OV2P6uZZ5FSM9Ttw", "Fixture author"),
            DateTimeOffset.UnixEpoch, "Fixture description", TimeSpan.FromSeconds(19), false,
            new[] { new Thumbnail("https://example.com/small.jpg", new Resolution(120, 90)),
                    new Thumbnail("https://example.com/large.jpg", new Resolution(1280, 720)) },
            Array.Empty<string>(), new Engagement(1234, 56, 0)), new StreamManifest(streams)])!;

    private static VideoOnlyStreamInfo VideoStream(string path, string codec, int height, Container? container = null) =>
        new($"https://example.com/{path}", container ?? Container.Mp4, new FileSize(1000), new Bitrate(500000),
            codec, new VideoQuality(height, 30), new Resolution(height * 16 / 9, height));

    private static AudioOnlyStreamInfo AudioStream(string path, long bitrate = 128000, Language? language = null, bool? isDefault = null) =>
        new($"https://example.com/{path}", Container.Mp4, new FileSize(1000), new Bitrate(bitrate), "mp4a.40.2", language, isDefault);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CancelHandler(Action<CancellationToken> cancel) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancel(cancellationToken);
            throw new InvalidOperationException("Expected cancellation before receiving a response.");
        }
    }

    private sealed class ObservedProxy : IWebProxy
    {
        public string? Host { get; private set; }
        public ICredentials? Credentials { get; set; }
        public bool IsBypassed(Uri host) => false;
        public Uri GetProxy(Uri destination)
        {
            Host = destination.Host;
            // Fail locally at the proxy instead of reaching YouTube during this test.
            return new Uri("http://127.0.0.1:1");
        }
    }
}
