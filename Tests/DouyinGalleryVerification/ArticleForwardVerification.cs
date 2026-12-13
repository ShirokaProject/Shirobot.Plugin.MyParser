using System.Reflection;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class ArticleForwardVerification
{
    public static async Task RunAsync()
    {
        foreach (var scenario in new[] { "mixed-links", "text-only", "mixed-video", "non-qq", "no-raw",
                     "forward-rejected", "long-text", "many-blocks", "many-images" })
        {
            var single = scenario == "text-only";
            var exceedsForwardLimits = scenario is "long-text" or "many-blocks" or "many-images";
            var videoEnabled = scenario == "mixed-video" || exceedsForwardLimits;
            var services = DispatchProxy.Create<IProviderHostServices, GalleryHost>();
            var captured = (GalleryHost)services;
            captured.RejectForward = scenario == "forward-rejected";
            var messages = DispatchProxy.Create<IMessageContext, ArticleMessages>();
            ((ArticleMessages)messages).SupportsRaw = scenario != "no-raw";
            var bot = DispatchProxy.Create<IBotContext, GalleryBot>();
            ((GalleryBot)bot).Messages = messages;
            var media = new ParsedMedia
            {
                ProviderId = "douyin", ProviderName = "抖音", MediaId = "article", Title = "测试文章",
                AuthorName = "作者", Kind = ParsedMediaKind.Article, CoverUrl = "https://example.com/cover.jpg",
                Assets = [new() { Kind = MediaAssetKind.Video, Url = "https://example.com/video.mp4" }],
                Content = single ? [new() { Kind = MediaContentKind.Text, Text = "只有正文" }]
                    : [new() { Kind = MediaContentKind.Heading, Text = "标题" },
                       new() { Kind = MediaContentKind.Text, Text = "第一段" },
                       new() { Kind = MediaContentKind.Image, Url = "https://example.com/image.jpg", Caption = "图片说明" },
                       new() { Kind = MediaContentKind.Video, Url = "https://example.com/video.mp4" },
                       new() { Kind = MediaContentKind.Text, Text = "最后一段" }],
            };
            IEnumerable<MediaContentBlock> extra = scenario switch
            {
                "long-text" => [new MediaContentBlock { Kind = MediaContentKind.Text, Text = new string('文', 4000) }],
                "many-blocks" => Enumerable.Range(1, 16).Select(i => new MediaContentBlock { Kind = MediaContentKind.Text, Text = $"段落 {i}" }),
                "many-images" => Enumerable.Range(1, 6).Select(i => new MediaContentBlock { Kind = MediaContentKind.Image, Url = $"https://example.com/{i}.jpg" }),
                _ => Enumerable.Empty<MediaContentBlock>(),
            };
            media = media with { Content = [.. media.Content, .. extra] };
            var type = typeof(MyParser.Provider.Douyin.Parsing.DouyinParser).Assembly
                .GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
            var card = new ArticleCard();
            var handler = Activator.CreateInstance(type, [new ProviderMessageHandlerContext(bot,
                 new PluginConfig { SendCoverImages = true, SendVideoSegment = videoEnabled }, new GalleryProvider(), services, card)
                 { Module = new MyParser.Provider.Douyin.DouyinProviderModule() }])!;
            var source = new MessageEvent
            {
                Platform = scenario == "non-qq" ? "telegram" : "qq", InstanceId = "test", Channel = new Channel("group", ChannelType.Group),
                SelfId = scenario == "many-images" ? "bot" : null,
                MessageId = "source", Sender = new User("tester"), Segments = [],
            };
            try
            {
                await ((Task)type.GetMethod("PresentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(handler, [source, media, false, CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) { throw new Exception($"Article scenario {scenario} failed: {ex.Message}", ex); }
            if (exceedsForwardLimits || scenario is "non-qq" or "no-raw" or "forward-rejected")
            {
                string[] expectedSends = scenario switch
                {
                    "forward-rejected" => ["base64://cover", "forward", "base64://article"],
                    "many-images" => ["base64://cover", "forward"],
                    _ => ["base64://article"],
                };
                if (card.ArticleRenders != 1 || !captured.Sends.SequenceEqual(expectedSends))
                    throw new Exception($"{scenario}: article previews were missing, duplicated, or out of order.");
                if (captured.ForwardAttempts != (scenario is "forward-rejected" or "many-images" ? 1 : 0))
                    throw new Exception($"{scenario}: unexpected article forward attempt.");
                if (scenario == "many-images" && captured.Forward is not
                    { Messages: [{ Segments: [QOutgoingImage { Uri: "base64://article" }] }] })
                    throw new Exception("The long article forward must contain only rendered preview pages.");
                if (captured.StandaloneSegmentSends != 0)
                    throw new Exception($"{scenario}: sent article content outside the forward or preview.");
                if (exceedsForwardLimits && (captured.VideoBuilds != 0 || captured.ImageBuilds != 0))
                    throw new Exception($"{scenario}: prepared media for a full article forward before rendering the preview.");
                continue;
            }
            if (captured.ForwardAttempts != 1 || captured.Forward is null) throw new Exception("Article escaped the merged forward.");
            var expected = single ? new[] { "只有正文" } : new[] { "【标题】", "第一段", "base64://image", "图片说明",
                videoEnabled ? "file:///tmp/live.mp4" : "正文视频：https://example.com/video.mp4", "最后一段" };
            // Inspect node payloads rather than preview text, which also contains the article text.
            var payload = string.Join("\n", captured.Forward.Messages.SelectMany(node => node.Segments).Select(segment =>
                System.Text.Json.JsonSerializer.Serialize(segment, segment.GetType(), new System.Text.Json.JsonSerializerOptions
                { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
            var previous = -1;
            foreach (var value in expected)
            {
                var position = payload.IndexOf(value, StringComparison.Ordinal);
                if (position <= previous) throw new Exception("Article content lost or reordered: " + value);
                previous = position;
            }
            if (!captured.Sends.SequenceEqual(["base64://cover", "forward"]) || captured.StandaloneSegmentSends != 0)
                throw new Exception("Expected a summary card followed by one merged forward.");
            if (captured.VideoBuilds != (videoEnabled ? 1 : 0)) throw new Exception("Article video delivery setting was ignored.");
        }
        Console.WriteLine("Douyin articles: summary before a QQ forward, and previews for long text, many blocks, or many images.");
        await VerifyHeyboxArticleAsync();
        await VerifyDouyinArticleMusicAsync();
    }

    private static async Task VerifyHeyboxArticleAsync()
    {
        var services = DispatchProxy.Create<IProviderHostServices, GalleryHost>();
        var host = (GalleryHost)services;
        var messages = DispatchProxy.Create<IMessageContext, ArticleMessages>();
        var bot = DispatchProxy.Create<IBotContext, GalleryBot>();
        ((GalleryBot)bot).Messages = messages;
        var media = new ParsedMedia
        {
            ProviderId = "heybox", ProviderName = "小黑盒", MediaId = "article", Kind = ParsedMediaKind.Article,
            Title = "文章", Content = [new() { Kind = MediaContentKind.Text, Text = "正文" }],
        };
        var type = typeof(MyParser.Provider.Douyin.Parsing.DouyinParser).Assembly
            .GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
        var card = new ArticleCard();
        using var handler = (IProviderMessageHandler)Activator.CreateInstance(type, [new ProviderMessageHandlerContext(bot,
            new PluginConfig { SendCoverImages = true }, new GalleryProvider(), services, card)
            { Module = new MyParser.Provider.Heybox.HeyboxProviderModule() }])!;
        var source = new MessageEvent { Platform = "qq", InstanceId = "test", Channel = Channel.Group("group"),
            MessageId = "source", Sender = new User("tester"), Segments = [] };
        await ((Task)type.GetMethod("PresentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(handler, [source, media, false, CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(5));
        if (card.ArticleRenders != 1 || !host.Sends.SequenceEqual(["base64://article"])
            || host.ForwardAttempts != 0 || host.StandaloneSegmentSends != 0 || host.AudioDownloads != 0)
            throw new Exception("Heybox articles must retain the v0.8.0 article card presentation without duplicate forwards or audio.");
        Console.WriteLine("Heybox articles retain their v0.8.0 article card presentation.");
    }

    private static async Task VerifyDouyinArticleMusicAsync()
    {
        foreach (var (platform, silk, withMusic, fallback) in new[]
        {
            ("qq", false, true, false), ("qq", true, true, false), ("telegram", false, true, false),
            ("telegram", true, true, false), ("qq", true, false, false), ("qq", true, true, true),
        })
        {
            var services = DispatchProxy.Create<IProviderHostServices, GalleryHost>();
            var host = (GalleryHost)services;
            host.RejectForward = fallback;
            var messages = DispatchProxy.Create<IMessageContext, ArticleMessages>();
            var bot = DispatchProxy.Create<IBotContext, GalleryBot>();
            ((GalleryBot)bot).Messages = messages;
            var media = new ParsedMedia
            {
                ProviderId = "douyin", ProviderName = "抖音", MediaId = "article-music", Kind = ParsedMediaKind.Article,
                Title = "文章", AuthorName = "作者", CoverUrl = "https://example.com/image.jpg",
                Assets = withMusic ? [new() { Kind = MediaAssetKind.Audio, Url = "https://example.com/music.mp3" }] : [],
                Content = [new() { Kind = MediaContentKind.Text, Text = "正文" }],
            };
            var type = typeof(MyParser.Provider.Douyin.Parsing.DouyinParser).Assembly
                .GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
            var card = new ArticleCard();
            using var handler = (IProviderMessageHandler)Activator.CreateInstance(type, [new ProviderMessageHandlerContext(bot,
                new PluginConfig { SendCoverImages = true, EnableSilkEncoding = silk }, new GalleryProvider(), services, card)
                { Module = new MyParser.Provider.Douyin.DouyinProviderModule() }])!;
            var source = new MessageEvent { Platform = platform, InstanceId = "test", Channel = new Channel("group", ChannelType.Group),
                MessageId = "source", Sender = new User("tester"), Segments = [] };
            await ((Task)type.GetMethod("PresentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(handler, [source, media, false, CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(5));
            if (host.AudioDownloads != (withMusic ? 1 : 0) || host.Voices != (withMusic ? 1 : 0)
                || host.SilkBuilds != (withMusic && silk && platform == "qq" ? 1 : 0))
                throw new Exception($"Article music must download and send exactly once with the selected voice policy: {platform}/{silk}/{withMusic}.");
            if (platform == "qq" && !fallback && host.Forward is not
                    { Messages: [{ Segments: [QOutgoingText { Text: "正文" }] }] }
                || (platform == "telegram" || fallback) && card.ArticleRenders != 1)
                throw new Exception("Article music displaced the article body or its long-image fallback.");
            string[] bodySends = platform == "telegram" ? ["base64://article"]
                : fallback ? ["base64://cover", "forward", "base64://article"]
                : ["base64://cover", "forward"];
            if (!host.Sends.SequenceEqual(withMusic ? [.. bodySends, "audio"] : bodySends))
                throw new Exception("Article music must follow the article body exactly once.");
            var expectedAudioPath = silk && platform == "qq" ? Path.ChangeExtension(GalleryHost.MusicPath, ".silk") : GalleryHost.MusicPath;
            if (withMusic && host.AudioUris.Single() != new Uri(expectedAudioPath).AbsoluteUri)
                throw new Exception("Article music used the wrong original/Silk audio file.");
        }
        Console.WriteLine("Douyin articles preserve their body and deliver background music once as original audio or Silk; articles without music remain silent.");
    }
}

public class ArticleMessages : DispatchProxy
{
    public bool SupportsRaw { get; set; } = true;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "GetMessageCapabilities")
            return new MessageCapabilities
            {
                NativeFeatures = MessageFeatures.Text | MessageFeatures.Image | MessageFeatures.Video | MessageFeatures.Audio
                    | (SupportsRaw ? MessageFeatures.Raw : MessageFeatures.None),
                MaxMediaSegments = 10,
            };
        throw new Exception("Article sent ordinary replies: " + method.Name);
    }
}

internal sealed class ArticleCard : IProviderMediaCardRenderer
{
    public int ArticleRenders { get; private set; }
    public Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default)
    {
        if (purpose == ProviderCardPurpose.Article) { ArticleRenders++; return Task.FromResult<string?>("base64://article"); }
        return Task.FromResult<string?>(purpose == ProviderCardPurpose.Main ? "base64://cover" : null);
    }
}
