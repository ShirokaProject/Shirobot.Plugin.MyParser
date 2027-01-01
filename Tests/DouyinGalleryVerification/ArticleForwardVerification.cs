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
        var douyin = new MyParser.Provider.Douyin.DouyinProviderModule();
        var article = new ParsedMedia
        {
            ProviderId = "douyin", ProviderName = "抖音", MediaId = "article", Kind = ParsedMediaKind.Article,
            Title = "测试文章", AuthorName = "作者", SourceUrl = "https://example.com/article",
            CoverUrl = "https://example.com/cover.jpg",
            Assets = [new() { Kind = MediaAssetKind.Video, Url = "https://example.com/video.mp4" }],
            Content = [
                new() { Kind = MediaContentKind.Heading, Text = "标题" },
                new() { Kind = MediaContentKind.Text, Text = "第一段" },
                new() { Kind = MediaContentKind.Image, Url = "https://example.com/image.jpg", Caption = "图片说明" },
                new() { Kind = MediaContentKind.Video, Url = "https://example.com/video.mp4" },
                new() { Kind = MediaContentKind.Text, Text = "最后一段" },
            ],
        };
        var qq = new MessageEvent
        {
            Platform = "qq", InstanceId = "test", Channel = Channel.Group("group"),
            SelfId = "bot", MessageId = "source", Sender = new User("tester"), Segments = [],
        };

        foreach (var withVideo in new[] { false, true })
        {
            var (host, card) = await DeliverAsync(douyin, article, qq, new PluginConfig { SendVideoSegment = withVideo });
            Check(card.ArticleRenders == 0 && host.Sends.SequenceEqual(["forward"]), "Expected one original-content forward.");
            var segments = host.Forward!.Messages.SelectMany(node => node.Segments).Select(segment => segment switch
            {
                QOutgoingText text => text.Text,
                QOutgoingImage image => image.Uri,
                QOutgoingVideo video => video.Uri,
                _ => throw new InvalidOperationException("Unexpected forward segment."),
            });
            Check(segments.SequenceEqual([
                "测试文章\n作者：作者\nhttps://example.com/article\n回复卡片上的图片编号（如 #1）取原图", "【标题】", "第一段", "#1", "base64://image", "图片说明",
                withVideo ? "file:///tmp/live.mp4" : "正文视频：https://example.com/video.mp4", "最后一段",
            ]), "Article metadata, original media and body were reordered or dropped.");
            Check(host.VideoBuilds == (withVideo ? 1 : 0), "The article video setting was ignored.");
        }

        foreach (var (name, target, extra, raw, rejected, missingImage) in new (
            string, MessageEvent, IReadOnlyList<MediaContentBlock>, bool, bool, bool)[]
        {
            ("official", qq with { Platform = "qq-official" }, [], false, false, false),
            ("no-raw", qq, [], false, false, false),
            ("private", qq with { Channel = Channel.Direct("user") }, [], true, false, false),
            ("other", qq with { Platform = "telegram" }, [], true, false, false),
            ("rejected", qq, [], true, true, false),
            ("missing-image", qq, [], true, false, true),
            ("long-text", qq, [new() { Kind = MediaContentKind.Text, Text = new string('文', 4000) }], true, false, false),
            ("many-blocks", qq, Enumerable.Range(1, 16).Select(i =>
                new MediaContentBlock { Kind = MediaContentKind.Text, Text = $"段落 {i}" }).ToArray(), true, false, false),
            ("many-images", qq, Enumerable.Range(1, 6).Select(i =>
                new MediaContentBlock { Kind = MediaContentKind.Image, Url = $"https://example.com/{i}.jpg" }).ToArray(), true, false, false),
        })
        {
            var media = article with { Content = [.. article.Content, .. extra] };
            var (host, card) = await DeliverAsync(douyin, media, target, new PluginConfig { SendVideoSegment = false },
                raw, rejected, missingImage);
            Check(card.ArticleRenders == 1 && card.LastMedia?.Content.SequenceEqual(media.Content) == true,
                $"{name}: the renderer did not receive the entire article.");
            Check(card.LastMaxPages == 3, $"{name}: wrong page budget.");
            Check(host.Sends.SequenceEqual(rejected ? ["forward", "base64://article"] : ["base64://article"]),
                $"{name}: delivery attempts were duplicated or out of order.");
            Check(host.ImageBuilds == (rejected || missingImage ? 1 : 0), $"{name}: prepared originals despite falling back directly.");
        }

        foreach (var (id, module) in new (string, IMyParserProviderModule)[]
        {
            ("heybox", new MyParser.Provider.Heybox.HeyboxProviderModule()),
            ("bilibili-article", new MyParser.Provider.BiliBili.BilibiliProviderModule()),
            ("douyin", douyin),
        })
        {
            var images = Enumerable.Range(1, 14).Select(index => new MediaContentBlock
            {
                Kind = MediaContentKind.Image, Url = $"https://example.com/picture-{index}.jpg",
            }).ToArray();
            var tail = new MediaContentBlock { Kind = MediaContentKind.Text, Text = "最后一段完整正文" };
            var media = article with
            {
                ProviderId = id, ProviderName = id, Kind = id == "heybox" ? ParsedMediaKind.Gallery : ParsedMediaKind.Article,
                Content = [.. article.Content.Where(block => block.Kind == MediaContentKind.Text), .. images, tail],
                Assets = images.Select(block => new MediaAsset { Kind = MediaAssetKind.Image, Url = block.Url }).ToArray(),
            };
            var source = qq with { Platform = "qq-official" };
            var (host, card) = await DeliverAsync(module, media, source, new PluginConfig(), pageCount: 3, afterDelivery: async (host, messages) =>
            {
                Check(host.ImageBuilds == 0, $"{id}: originals were downloaded before a numbered reply.");
                Check(host.StandaloneSegmentSends == 0 && host.ImagesSent == 3, "Article pages must be sent as images without chat captions.");
                Check(messages.Replies.Select(entry => entry.Reference.MessageId).SequenceEqual(["article-1", "article-2", "article-3"]),
                    "The reply was not attached to every confirmed page.");
                var (reference, replyHandler) = messages.Replies[^1];
                Check(reference.Channel == source.Channel, "The reply was attached to the wrong channel.");
                var reply = source with { MessageId = "reply", Segments = [new TextSegment("#14")] };
                await replyHandler(reply with { Channel = Channel.Group("other") });
                Check(host.ImageBuilds == 0, "A reply from another group accessed the numbered image.");
                await replyHandler(reply);
                Check(host.ImageBuilds == 1 && host.LastImageRequest?.ImageUrl == images[^1].Url,
                    $"{id}: reply #14 did not request the original 14th body image.");
            });
            Check(card.ArticleRenders == 1 && card.LastMedia?.Content.Last() == tail
                && host.Sends.SequenceEqual(["base64://article", "base64://article-2", "base64://article-3", "base64://image"]),
                $"{id}: the provider's article renderer was bypassed.");

            var (previewHost, previewCard) = await DeliverAsync(module, media, source, new PluginConfig { DevelopmentMode = true },
                pageCount: 3, afterDelivery: (_, messages) =>
                {
                    Check(messages.Replies.Count == 0, "Development preview registered numbered replies.");
                    return Task.CompletedTask;
                });
            Check(previewCard.ArticleRenders == 1 && previewCard.LastMedia?.Content.Last() == tail
                && previewHost.ImageBuilds == 0 && previewHost.Sends.SequenceEqual(["base64://article", "base64://article-2", "base64://article-3"]),
                $"{id}: development preview did not use the article cards.");
        }

        foreach (var (platform, silk, withMusic, rejected) in new[]
        {
            ("qq", false, true, false), ("qq", true, true, false), ("telegram", false, true, false),
            ("telegram", true, true, false), ("qq", true, false, false), ("qq", true, true, true),
        })
        {
            var media = article with
            {
                Assets = withMusic ? [new() { Kind = MediaAssetKind.Audio, Url = "https://example.com/music.mp3" }] : [],
                Content = [new() { Kind = MediaContentKind.Text, Text = "正文" }],
            };
            var (host, _) = await DeliverAsync(douyin, media, qq with { Platform = platform },
                new PluginConfig { EnableSilkEncoding = silk }, rejected: rejected);
            string[] sends = platform != "qq" ? ["base64://article"] : rejected ? ["forward", "base64://article"] : ["forward"];
            Check(host.Sends.SequenceEqual(withMusic ? [.. sends, "audio"] : sends), "Article music was duplicated or displaced the body.");
            Check(host.AudioDownloads == (withMusic ? 1 : 0) && host.SilkBuilds == (withMusic && silk && platform == "qq" ? 1 : 0),
                "Wrong article music delivery policy.");
            var path = silk && platform == "qq" ? Path.ChangeExtension(GalleryHost.MusicPath, ".silk") : GalleryHost.MusicPath;
            Check(!withMusic || host.AudioUris.Single() == new Uri(path).AbsoluteUri, "Wrong article music file.");
        }

        Console.WriteLine("Article verification passed: original forwards, provider cards, limits, fallback and Douyin article audio.");
    }

    private static async Task<(GalleryHost, ArticleCard)> DeliverAsync(IMyParserProviderModule module,
        ParsedMedia media, MessageEvent source, PluginConfig config, bool raw = true, bool rejected = false, bool missingImage = false,
        Func<GalleryHost, ArticleMessages, Task>? afterDelivery = null, int pageCount = 1)
    {
        var services = DispatchProxy.Create<IProviderHostServices, GalleryHost>();
        var host = (GalleryHost)services;
        host.RejectForward = rejected;
        host.MissingThumbnail = missingImage;
        var messages = DispatchProxy.Create<IMessageContext, ArticleMessages>();
        ((ArticleMessages)messages).SupportsRaw = raw;
        var bot = DispatchProxy.Create<IBotContext, GalleryBot>();
        ((GalleryBot)bot).Messages = messages;
        var card = new ArticleCard(pageCount);
        var type = typeof(MyParser.Provider.Douyin.Parsing.DouyinParser).Assembly
            .GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
        using var handler = (IProviderMessageHandler)Activator.CreateInstance(type,
            [new ProviderMessageHandlerContext(bot, config, new GalleryProvider(), services, card) { Module = module }])!;
        await ((Task)type.GetMethod("PresentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(handler, [source, media, false, CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(5));
        if (afterDelivery is not null)
            await afterDelivery(host, (ArticleMessages)messages);
        return (host, card);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

public class ArticleMessages : DispatchProxy
{
    public bool SupportsRaw { get; set; } = true;
    public List<(MessageReference Reference, ReplyMessageHandler Handler)> Replies { get; } = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "SubscribeReply")
        {
            Replies.Add(((MessageReference)args![0]!, (ReplyMessageHandler)args[2]!));
            return DispatchProxy.Create<IReplySubscription, NoopSubscription>();
        }
        if (method.Name == "GetMessageCapabilities")
            return new MessageCapabilities
            {
                NativeFeatures = MessageFeatures.Text | MessageFeatures.Image | MessageFeatures.Video | MessageFeatures.Audio
                    | (SupportsRaw ? MessageFeatures.Raw : MessageFeatures.None),
            };
        throw new InvalidOperationException(method.Name);
    }
}

internal sealed class ArticleCard(int pageCount) : IProviderArticleCardRenderer
{
    public int ArticleRenders { get; private set; }
    public ParsedMedia? LastMedia { get; private set; }
    public int? LastMaxPages { get; private set; }

    public Task<IReadOnlyList<string>> RenderArticleAsync(ParsedMedia media, int? maxPages, CancellationToken cancellationToken)
    {
        ArticleRenders++;
        LastMedia = media;
        LastMaxPages = maxPages;
        return Task.FromResult<IReadOnlyList<string>>(Enumerable.Range(1, pageCount)
            .Select(index => index == 1 ? "base64://article" : $"base64://article-{index}").ToArray());
    }

    public Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Expected the article renderer.");
}
