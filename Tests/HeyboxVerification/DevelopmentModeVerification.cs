using System.Reflection;
using MyParser.Provider.BiliBili;
using MyParser.Provider.Douyin;
using MyParser.Provider.Heybox;
using MyParser.Provider.NetEaseCloudMusic;
using MyParser.Provider.WeixinChannels;
using MyParser.Provider.X;
using MyParser.Provider.YouTube;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.MessageHandling;

internal static class DevelopmentModeVerification
{
    internal static async Task RunAsync()
    {
        await AllProvidersAndKinds_SendOnlyPreviewCardWithoutDownloadsAsync();
        await SkippedDownloads_LogCompleteDistinctCandidateUrlsAsync();
        await CommentsOnly_DoesNotRegisterOriginalMediaRepliesAsync();
        await NormalMode_StillDownloadsAndSendsGalleryAsync();
    }

    private static async Task AllProvidersAndKinds_SendOnlyPreviewCardWithoutDownloadsAsync()
    {
        (string Id, IMyParserProviderModule Module)[] providers =
        [
            ("bilibili", new BilibiliProviderModule()),
            ("bilibili-article", new BilibiliProviderModule()),
            ("bilibili-bangumi", new BilibiliProviderModule()),
            ("bilibili-live", new BilibiliProviderModule()),
            ("douyin", new DouyinProviderModule()),
            ("heybox", new HeyboxProviderModule()),
            ("neteasecloudmusic", new NetEaseCloudMusicProviderModule()),
            ("weixinchannels", new WeixinChannelsProviderModule()),
            ("youtube", new YouTubeProviderModule()),
            ("x", new XProviderModule()),
        ];
        var cases = 0;
        foreach (var (id, module) in providers)
        foreach (var kind in Enum.GetValues<ParsedMediaKind>())
        foreach (var coversEnabled in new[] { true, false })
        {
            var config = new PluginConfig { DevelopmentMode = true, SendCoverImages = coversEnabled };
            var media = Media(id, kind);
            var sent = new List<ImageSegment>();
            var reactions = new List<string>();
            var renders = new List<ProviderCardPurpose>();
            var host = Proxy<IProviderHostServices>((method, args) => method.Name switch
            {
                "ReactAsync" => React((string)args[1]!),
                "SendImageAsync" => Send((ImageSegment)args[1]!),
                _ => throw new Exception($"Development mode invoked {method.Name} for {id}/{kind}."),
            });
            var renderer = Proxy<IProviderMediaCardRenderer>((_, args) =>
            {
                renders.Add((ProviderCardPurpose)args[1]!);
                return Task.FromResult<string?>("base64://preview");
            });
            using var handler = new UnifiedMediaMessageHandler(new ProviderMessageHandlerContext(
                RejectBotAccess(), config, new FixedProvider(media), host, renderer) { Module = module });

            await handler.ParseAndReplyAsync(Source, media.SourceUrl!);

            Check(sent is [{ Uri: "base64://preview" }], $"Expected exactly one preview card for {id}/{kind}.");
            Check(renders.SequenceEqual([ProviderCardPurpose.Main]), $"Full article/comment rendering started for {id}/{kind}.");
            Check(reactions.SequenceEqual(["351", "426"]), $"Preview did not complete for {id}/{kind}.");
            cases++;

            Task React(string face) { reactions.Add(face); return Task.CompletedTask; }
            Task<SentMessage> Send(ImageSegment image) { sent.Add(image); return Task.FromResult(new SentMessage("preview")); }
        }
        Console.WriteLine($"PASS {nameof(AllProvidersAndKinds_SendOnlyPreviewCardWithoutDownloadsAsync)}: {cases} cases.");
    }

    private static async Task SkippedDownloads_LogCompleteDistinctCandidateUrlsAsync()
    {
        var media = Media("douyin", ParsedMediaKind.Gallery);
        var logs = new List<string>();
        using var scope = BotLog.BeginScope(Proxy<IConsoleLogger>((method, args) =>
        {
            if (method.Name == "Info") logs.Add((string)args[0]!);
            return null;
        }));
        var host = Proxy<IProviderHostServices>((method, _) => method.Name switch
        {
            "ReactAsync" => Task.CompletedTask,
            "SendImageAsync" => Task.FromResult(new SentMessage("preview")),
            _ => throw new Exception("Unexpected operation: " + method.Name),
        });
        var renderer = Proxy<IProviderMediaCardRenderer>((_, _) => Task.FromResult<string?>("base64://preview"));
        using var handler = new UnifiedMediaMessageHandler(new ProviderMessageHandlerContext(RejectBotAccess(),
            new PluginConfig { DevelopmentMode = true }, new FixedProvider(media), host, renderer));

        await handler.ParseAndReplyAsync(Source, media.SourceUrl!);

        string[] expected = ["video.mp4?sign=a%2Fb&expires=123", "backup.mp4?x=1&y=2", "audio.mp3", "image.jpg",
            "live.m3u8", "body.jpg", "body.mp4", "music.mp3", "live-photo.mov"];
        var downloadLogs = logs.Where(log => log.Contains("待下载链接（已跳过）", StringComparison.Ordinal)).ToArray();
        Check(downloadLogs.Length == expected.Length, "Download links were missing, duplicated or included empty values.");
        foreach (var suffix in expected)
            Check(downloadLogs.Count(log => log.EndsWith("url=https://media.test/" + suffix, StringComparison.Ordinal)) == 1,
                "Missing complete download URL: " + suffix);
        Check(downloadLogs.All(log => log.Contains("provider=douyin, media_id=development-test, kind=", StringComparison.Ordinal)),
            "Download URL logs lost provider, media ID or media kind.");
        Console.WriteLine($"PASS {nameof(SkippedDownloads_LogCompleteDistinctCandidateUrlsAsync)}.");
    }

    private static async Task CommentsOnly_DoesNotRegisterOriginalMediaRepliesAsync()
    {
        var media = Media("douyin", ParsedMediaKind.Video);
        var purposes = new List<ProviderCardPurpose>();
        var cards = 0;
        var host = Proxy<IProviderHostServices>((method, _) => method.Name switch
        {
            "ReactAsync" => Task.CompletedTask,
            "SendImageAsync" => Send(),
            _ => throw new Exception("Unexpected comment operation: " + method.Name),
        });
        var renderer = Proxy<IProviderMediaCardRenderer>((_, args) =>
        {
            purposes.Add((ProviderCardPurpose)args[1]!);
            return Task.FromResult<string?>("base64://comments");
        });
        using var handler = new UnifiedMediaMessageHandler(new ProviderMessageHandlerContext(RejectBotAccess(),
            new PluginConfig { DevelopmentMode = true }, new FixedProvider(media), host, renderer));

        await handler.ParseAndReplyAsync(Source, media.SourceUrl!, mode: ParseRequestMode.CommentsOnly);

        Check(cards == 1 && purposes.SequenceEqual([ProviderCardPurpose.Comments]), "Comment-only mode did not send its comment card.");
        Console.WriteLine($"PASS {nameof(CommentsOnly_DoesNotRegisterOriginalMediaRepliesAsync)}.");
        Task<SentMessage> Send() { cards++; return Task.FromResult(new SentMessage("comments")); }
    }

    private static async Task NormalMode_StillDownloadsAndSendsGalleryAsync()
    {
        const string imageUrl = "https://media.test/normal.jpg";
        var media = Media("x", ParsedMediaKind.Gallery) with
        {
            Assets = [new MediaAsset { Kind = MediaAssetKind.Image, Url = imageUrl }],
            Content = [], Attributes = new Dictionary<string, string>(),
        };
        var downloads = new List<string>();
        var sent = new List<MessageSegment>();
        var host = Proxy<IProviderHostServices>((method, args) => method.Name switch
        {
            "ReactAsync" => Task.CompletedTask,
            "BuildProviderImageAsync" => Download((ProviderImageBuildRequest)args[0]!),
            "SendSegmentsAsync" => Send((IReadOnlyList<MessageSegment>)args[1]!),
            _ => throw new Exception("Unexpected normal mode operation: " + method.Name),
        });
        using var handler = new UnifiedMediaMessageHandler(new ProviderMessageHandlerContext(RejectBotAccess(),
            new PluginConfig { SendCoverImages = false }, new FixedProvider(media), host));

        await handler.ParseAndReplyAsync(Source, media.SourceUrl!);

        Check(downloads.SequenceEqual([imageUrl]) && sent is [ImageSegment { Uri: "base64://original" }],
            "Normal mode no longer downloads and sends gallery images.");
        Console.WriteLine($"PASS {nameof(NormalMode_StillDownloadsAndSendsGalleryAsync)}.");
        Task<ProviderImageBuildResult> Download(ProviderImageBuildRequest request)
        {
            downloads.Add(request.ImageUrl!);
            return Task.FromResult(new ProviderImageBuildResult("base64://original", null));
        }
        Task<SentMessage> Send(IReadOnlyList<MessageSegment> segments)
        {
            sent.AddRange(segments);
            return Task.FromResult(new SentMessage("original"));
        }
    }

    private static ParsedMedia Media(string id, ParsedMediaKind kind) => new()
    {
        ProviderId = id, ProviderName = id, MediaId = "development-test", Kind = kind,
        SourceUrl = "https://source.test/post", Title = "Development preview",
        MusicUrl = "https://media.test/music.mp3",
        Assets =
        [
            new() { Kind = MediaAssetKind.Video, Url = "https://media.test/video.mp4?sign=a%2Fb&expires=123",
                BackupUrls = ["https://media.test/backup.mp4?x=1&y=2", "", "https://media.test/backup.mp4?x=1&y=2"] },
            new() { Kind = MediaAssetKind.Audio, Url = "https://media.test/audio.mp3" },
            new() { Kind = MediaAssetKind.Image, Url = "https://media.test/image.jpg" },
            new() { Kind = MediaAssetKind.LiveStream, Url = "https://media.test/live.m3u8" },
        ],
        Content =
        [
            new() { Kind = MediaContentKind.Image, Url = "https://media.test/image.jpg" },
            new() { Kind = MediaContentKind.Image, Url = "https://media.test/body.jpg" },
            new() { Kind = MediaContentKind.Video, Url = "https://media.test/body.mp4" },
            new() { Kind = MediaContentKind.Text, Text = "Comment with image", Attributes = new Dictionary<string, string>
                { ["category"] = "comment", ["image_url"] = "https://media.test/comment.jpg" } },
        ],
        Attributes = new Dictionary<string, string>
        {
            ["gallery_live_photo_0"] = "https://media.test/live-photo.mov", ["live_status"] = "1",
            ["is_dynamic"] = "true", ["pages"] = "2",
        },
    };

    private static MessageEvent Source => new()
    {
        Platform = "qq", InstanceId = "development", MessageId = "source", Channel = Channel.Group("group"),
        Sender = new User("user"), Segments = [],
    };

    private sealed class FixedProvider(ParsedMedia media) : IParseProvider
    {
        public string Id => media.ProviderId;
        public string Name => media.ProviderName;
        public bool CanHandle(string text) => true;
        public Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(media);
    }

    private static IBotContext RejectBotAccess() => Proxy<IBotContext>((method, _) =>
        throw new Exception("Unexpected bot access or reply subscription: " + method.Name));

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        var result = DispatchProxy.Create<T, RenderHost>();
        ((RenderHost)(object)result).InvokeMethod = (method, args) => invoke(method, args ?? []);
        return result;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
