using System.Reflection;
using SkiaSharp;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class YouTubeVideoThumbnailVerification
{
    public static async Task VerifyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "youtube-thumbnail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runtime = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!;
        var factory = runtime.GetProperty("TemporaryDirectoryFactory")!;
        var previous = factory.GetValue(null);
        factory.SetValue(null, (Func<TemporaryDirectory>)(() => new TemporaryDirectory(root, DateTimeOffset.UtcNow.AddHours(1))));
        var video = Path.Combine(root, "fixture.mp4");
        // No embedded artwork: the thumbnail must come from the configured proxy.
        await File.WriteAllBytesAsync(video, new byte[64]);
        var bot = DispatchProxy.Create<IBotContext, CardBot>();
        using var fixture = new CardImageFixture();
        try
        {
            await Thumbnail_UsesConfiguredProtocolAsync();
            await FittedThumbnail_UsesConfiguredProtocolAsync();
            await MissingThumbnail_DoesNotReturnRemoteUrlAsync();
            await DisabledCover_DoesNotFetchThumbnailAsync();
            Shorts_PrefersPortraitCoverWithFallback();
            await Cover_FitsVideoWithoutCroppingAsync();
            Console.WriteLine("YouTube video thumbnail verification passed (6 cases, Base64/File/HTTP, portrait selection and uncropped artwork).");
        }
        finally
        {
            factory.SetValue(null, previous);
            Directory.Delete(root, true);
        }

        async Task Thumbnail_UsesConfiguredProtocolAsync()
        {
            foreach (var protocol in new[] { 0, 1, 2 })
            {
                var config = new PluginConfig { FileProtocol = protocol, HttpProxy = fixture.Url };
                using var services = CreateServices(config);
                var before = fixture.Requests;
                var thumbnailUrl = fixture.Url + $"thumbnail-{protocol}.png";
                var result = await ((IProviderHostServices)services).BuildLocalVideoSegmentAsync(config,
                    new ProviderLocalVideoSegmentRequest("YouTube", "fixture", video, new Uri(video).AbsoluteUri,
                        thumbnailUrl));
                var thumbnail = result.Segment.ThumbnailUri;
                Check(fixture.Requests == before + 1 && thumbnail is not null
                      && thumbnail != thumbnailUrl,
                    "YouTube thumbnail must be fetched through the plugin proxy before reaching the adapter.");
                byte[] actual;
                if (protocol == 0)
                {
                    Check(thumbnail!.StartsWith("base64://"), "Base64 transport ignored.");
                    actual = Convert.FromBase64String(thumbnail[9..]);
                }
                else if (protocol == 1)
                {
                    Check(new Uri(thumbnail!).IsFile, "File transport ignored.");
                    actual = await File.ReadAllBytesAsync(new Uri(thumbnail!).LocalPath);
                }
                else
                {
                    Check(new Uri(thumbnail!).IsLoopback, "HTTP thumbnail must be hosted locally.");
                    using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                    actual = await http.GetByteArrayAsync(thumbnail);
                }
                Check(actual.SequenceEqual(CardRender.Png), "Downloaded thumbnail bytes changed.");
            }
        }

        async Task FittedThumbnail_UsesConfiguredProtocolAsync()
        {
            foreach (var protocol in new[] { 0, 1, 2 })
            {
                var config = new PluginConfig { FileProtocol = protocol, HttpProxy = fixture.Url };
                using var services = CreateServices(config);
                var result = await ((IProviderHostServices)services).BuildLocalVideoSegmentAsync(config,
                    new ProviderLocalVideoSegmentRequest("YouTube", "fitted", video, new Uri(video).AbsoluteUri,
                        fixture.Url + $"fitted-{protocol}.png") { VideoWidth = 1280, VideoHeight = 720 });
                var thumbnail = result.Segment.ThumbnailUri ?? throw new InvalidOperationException("Fitted thumbnail missing.");
                byte[] bytes;
                if (protocol == 0)
                {
                    Check(thumbnail.StartsWith("base64://"), "Fitted thumbnail ignored Base64 transport.");
                    bytes = Convert.FromBase64String(thumbnail[9..]);
                }
                else if (protocol == 1)
                {
                    Check(new Uri(thumbnail).IsFile, "Fitted thumbnail ignored File transport.");
                    bytes = await File.ReadAllBytesAsync(new Uri(thumbnail).LocalPath);
                }
                else
                {
                    Check(new Uri(thumbnail).IsLoopback, "Fitted thumbnail ignored local HTTP transport.");
                    using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                    bytes = await http.GetByteArrayAsync(thumbnail);
                }
                using var decoded = SKBitmap.Decode(bytes);
                Check(decoded is { Width: 720, Height: 405 }, "Adapter thumbnail must retain the video's 16:9 aspect ratio.");
            }
        }

        async Task MissingThumbnail_DoesNotReturnRemoteUrlAsync()
        {
            var config = new PluginConfig { FileProtocol = 1, HttpProxy = fixture.Url };
            using var services = CreateServices(config);
            var result = await ((IProviderHostServices)services).BuildLocalVideoSegmentAsync(config,
                new ProviderLocalVideoSegmentRequest("YouTube", "unavailable", video, new Uri(video).AbsoluteUri,
                    fixture.Url + "thumbnail-unavailable"));
            Check(result.Segment.ThumbnailUri is null, "Failed thumbnail must not fall back to a remote YouTube URL.");
            Check(new Uri(result.Segment.Uri).IsFile, "Missing thumbnail must preserve the local video.");
        }

        async Task DisabledCover_DoesNotFetchThumbnailAsync()
        {
            var config = new PluginConfig { SendYouTubeCover = false, HttpProxy = fixture.Url };
            using var services = CreateServices(config);
            var before = fixture.Requests;
            var result = await ((IProviderHostServices)services).BuildLocalVideoSegmentAsync(config,
                new ProviderLocalVideoSegmentRequest("YouTube", "disabled", video, new Uri(video).AbsoluteUri,
                    fixture.Url + "disabled"));
            Check(fixture.Requests == before && result.Segment.ThumbnailUri is null, "Disabled cover must skip thumbnail fetching.");
        }

        void Shorts_PrefersPortraitCoverWithFallback()
        {
            var candidates = typeof(MyParser.Provider.YouTube.YouTubeProviderModule).Assembly.GetType("MyParser.Provider.YouTube.YouTubeThumbnails", true)!
                .GetMethod("GetCandidates")!;
            string[] Get(int width, int height) => ((IEnumerable<string>)candidates.Invoke(null,
                ["ehVvnIU79pI", "https://example.com/landscape.jpg", width, height])!).ToArray();
            Check(Get(720, 1280).SequenceEqual(new[]
                { "https://i.ytimg.com/vi/ehVvnIU79pI/oar2.jpg", "https://example.com/landscape.jpg" }),
                "Shorts must prefer original portrait artwork and retain the regular cover as fallback.");
            Check(Get(1280, 720).SequenceEqual(new[] { "https://example.com/landscape.jpg" }),
                "Landscape videos must not request portrait artwork.");
        }

        async Task Cover_FitsVideoWithoutCroppingAsync()
        {
            var image = Path.Combine(root, "edge-markers.png");
            using (var source = new SKBitmap(160, 120))
            {
                using var canvas = new SKCanvas(source);
                canvas.Clear(SKColors.White);
                using var paint = new SKPaint();
                paint.Color = SKColors.Red; canvas.DrawRect(0, 0, 8, 120, paint);
                paint.Color = SKColors.Blue; canvas.DrawRect(152, 0, 8, 120, paint);
                paint.Color = SKColors.Lime; canvas.DrawRect(8, 0, 144, 8, paint);
                paint.Color = SKColors.Yellow; canvas.DrawRect(8, 112, 144, 8, paint);
                using var file = File.Create(image);
                source.Encode(file, SKEncodedImageFormat.Png, 100);
            }
            var fit = typeof(MyParser.Provider.YouTube.YouTubeProviderModule).Assembly.GetType("Shirobot.Plugin.MyParser.Downloading.VideoThumbnailExtractor", true)!
                .GetMethod("FitCoverToVideoAsync")!;
            foreach (var (width, height, expectedWidth, expectedHeight) in new[]
                     { (720, 1280, 405, 720), (1280, 720, 720, 405), (640, 480, 160, 120) })
            {
                var path = await (Task<string>)fit.Invoke(null, [image, width, height, CancellationToken.None])!;
                using var actual = SKBitmap.Decode(path);
                Check(actual.Width == expectedWidth && actual.Height == expectedHeight,
                    $"Thumbnail must match the video shape: {width}x{height}.");
                var scale = Math.Min(actual.Width / 160d, actual.Height / 120d);
                var left = (actual.Width - 160 * scale) / 2;
                var top = (actual.Height - 120 * scale) / 2;
                CheckColor(left + 4 * scale, actual.Height / 2d, SKColors.Red);
                CheckColor(left + 156 * scale, actual.Height / 2d, SKColors.Blue);
                CheckColor(actual.Width / 2d, top + 4 * scale, SKColors.Lime);
                CheckColor(actual.Width / 2d, top + 116 * scale, SKColors.Yellow);
                if (width == 640) Check(path == image, "Matching artwork must retain its original file and quality.");
                else CheckColor(1, 1, SKColors.Black);

                void CheckColor(double x, double y, SKColor expected)
                {
                    var color = actual.GetPixel((int)x, (int)y);
                    Check(Math.Abs(color.Red - expected.Red) < 30 && Math.Abs(color.Green - expected.Green) < 30
                          && Math.Abs(color.Blue - expected.Blue) < 30,
                        $"Artwork edge was cropped or stretched: {width}x{height}, point=({x:F0},{y:F0}), color={color}.");
                }
            }
        }

        IDisposable CreateServices(PluginConfig config) => (IDisposable)Activator.CreateInstance(
            typeof(MyParser.Provider.YouTube.YouTubeProviderModule).Assembly
                .GetType("Shirobot.Plugin.MyParser.ProviderHostServices", true)!, [bot, config])!;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
