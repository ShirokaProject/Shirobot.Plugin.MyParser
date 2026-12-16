// 一键渲染全部卡片预览：dotnet run --project Tests/CardPreview [输出目录]
// 输出 all-light.png / all-dark.png（默认在 Tests/CardPreview/out，已被 .gitignore 忽略）。
// 总览包含全部卡片：各平台媒体卡、评论卡、文章长图、X、YouTube、通用兜底卡与全部失败卡片（模拟数据）。
// 只出评论卡：dotnet run --project Tests/CardPreview -- --comments
// 单张失败卡：dotnet run --project Tests/CardPreview -- --douyin-login-required（其余见 FailurePreviews）
// 抖音原声单卡（真实数据）：dotnet run --project Tests/CardPreview -- --douyin-music [输出目录] [音乐ID] [详情JSON] [封面] [头像]
// B 站直播头像预览：--bilibili-live [输出目录] [封面] [头像] [头像框]
// 评论卡页脚预览：--comment-footer [输出目录]
// 小黑盒文章预览：--heybox-article [输出目录]
// 小黑盒摘要卡预览：--heybox-cover [输出目录]
// 网易云 #wyy 用法与候选列表卡预览：--netease-search [输出目录]
// 网易云专辑卡预览（真实数据）：--netease-album [输出目录] [专辑链接]
// 默认使用仓库自带的演示图片（src/MyParser/Assets/Demo）。
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using MyParser.Provider.NetEaseCloudMusic.Views;
using MyParser.Provider.NetEaseCloudMusic.Parsing;
using MyParser.Provider.Heybox.Views;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;
using System.Reflection;
using MyParser.Provider.BiliBili.Views;
using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Views;
using MyParser.Provider.X.Views;
using MyParser.Provider.YouTube.Views;
using MyParser.Provider.Douyin.Parsing;
using System.Text.Json;

var repo = FindRepositoryRoot();
var assets = Path.Combine(repo, "src", "MyParser", "Assets", "Demo");
var preview = args.FirstOrDefault(arg => arg is "--bilibili-failure" or "--bilibili-video-unavailable"
    or "--douyin-failure" or "--douyin-content-unavailable" or "--bilibili-login-required" or "--douyin-login-required"
    or "--bilibili-media-delivery" or "--douyin-media-delivery" or "--generic-media-delivery"
    or "--heybox-failure" or "--weixin-channels-failure" or "--douyin-music"
    or "--bilibili-live" or "--comments" or "--comment-footer" or "--youtube" or "--heybox-article" or "--heybox-cover"
    or "--netease-search" or "--netease-album");
var paths = args.Where(arg => arg != preview).ToArray();
var output = paths.FirstOrDefault() is { } outputPath
    ? Path.GetFullPath(outputPath)
    : Path.Combine(repo, "Tests", "CardPreview", "out");
Directory.CreateDirectory(output);
AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
var fontFamily = new FontFamily(OperatingSystem.IsMacOS() ? "PingFang SC" : OperatingSystem.IsWindows() ? "Microsoft YaHei" : "Noto Sans CJK SC");

if (preview == "--netease-album")
{
    var url = paths.ElementAtOrDefault(1) ?? "https://music.163.com/album?id=18905";
    using var provider = new NetEaseParseProvider(new NetEaseParser(new PluginConfig()));
    var album = provider.ParseAsync(url).GetAwaiter().GetResult();
    if (album.Kind != ParsedMediaKind.Collection)
        throw new ArgumentException("请输入网易云音乐专辑链接。");

    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    using var cover = DownloadCover(album.CoverUrl);
    var trackCovers = new Dictionary<string, Bitmap?>(StringComparer.Ordinal);
    try
    {
        var urls = album.Content.Select(track => track.Attributes.GetValueOrDefault("cover_url")).OfType<string>()
            .Where(trackUrl => trackUrl.Length > 0 && trackUrl != album.CoverUrl).Distinct(StringComparer.Ordinal);
        foreach (var trackUrl in urls) trackCovers.Add(trackUrl, DownloadCover(trackUrl));
        var model = NetEaseSearchCardViewModel.ForAlbum(album, cover, trackCovers);
        RenderSingleCard("netease-album", () => new NetEaseSearchCard { DataContext = model },
            useHostScaling: true, dpi: NetEaseSearchCard.RenderDpi);
    }
    finally
    {
        foreach (var trackCover in trackCovers.Values) trackCover?.Dispose();
    }
    return;

    Bitmap? DownloadCover(string? coverUrl)
    {
        if (string.IsNullOrWhiteSpace(coverUrl)) return null;
        try
        {
            using var image = new MemoryStream(http.GetByteArrayAsync(coverUrl).GetAwaiter().GetResult());
            return new Bitmap(image);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ArgumentException)
        {
            Console.WriteLine($"跳过不可用封面：{ex.Message}");
            return null;
        }
    }
}

if (preview == "--netease-search")
{
    RenderSingleCard("wyy-usage", () => new NetEaseSearchCard { DataContext = NetEaseSearchCardViewModel.Usage },
        useHostScaling: true, dpi: NetEaseSearchCard.RenderDpi);

    using var portraitCover = new Bitmap(Path.Combine(assets, "avatar.jpg"));
    using var landscapeCover = new Bitmap(Path.Combine(assets, "background.png"));
    var results = NetEaseSearchCardViewModel.ForResults("晴天",
    [
        new(1, "晴天", "周杰伦", "叶惠美", "portrait") { DurationMs = 269000 },
        new(2, "晴天（现场版）", "周杰伦", "现场精选", "landscape") { DurationMs = 265000 },
        new(3, "晴天（钢琴版）", "示例歌手", "钢琴精选", "portrait") { DurationMs = 203000 },
        new(4, "晴天（吉他版）", "示例歌手", "午后吉他", "landscape") { DurationMs = 242000 },
        new(5, "晴天（伴奏）", "示例歌手", "伴奏合集", null) { DurationMs = 269000 },
        new(6, "等一个晴天", "示例歌手", "关于天气", "landscape") { DurationMs = 229000 },
        new(7, "下一个晴天", "示例歌手", "夏日漫步", "portrait") { DurationMs = 180000 },
        new(8, "晴天后的海（夏日音乐节现场版）", "示例歌手 / 海岸线乐队", "夏日漫步 · 现场录音精选", "portrait") { DurationMs = 220000 },
        new(9, "雨过晴天 (Cover)", "Hello, Happy World!", "アコースティックライブ", "landscape") { DurationMs = 238000 },
        new(10, "把今天留给晴天", "示例歌手", "周末歌单", "portrait") { DurationMs = 212000 },
    ], new Dictionary<string, Bitmap?> { ["portrait"] = portraitCover, ["landscape"] = landscapeCover });
    RenderSingleCard("wyy-results", () => new NetEaseSearchCard { DataContext = results },
        useHostScaling: true, dpi: NetEaseSearchCard.RenderDpi);
    return;
}

if (preview == "--comment-footer")
{
    foreach (var (name, platform, hasGif, hasMore, page, expectedHint) in new[]
    {
        ("bilibili-next", MediaCardPlatform.Bilibili, false, true, 1, "回复「下一页」或「全部」"),
        ("bilibili-last", MediaCardPlatform.Bilibili, false, false, 5, ""),
        ("douyin-single", MediaCardPlatform.Douyin, true, false, 1, "回复图片编号(如 #1) 取原图/GIF"),
        ("douyin-next", MediaCardPlatform.Douyin, true, true, 3, "回复「下一页」或「全部」\n回复图片编号(如 #1) 取原图/GIF"),
    })
    foreach (var width in new[] { 320, 145 })
    {
        var model = new CommentCardViewModel
        {
            Platform = platform, SourceMeta = "共 41 条评论", HasGif = hasGif, HasMoreComments = hasMore, PageNumber = page,
            Comments = [new CommentCardItem { UserName = "示例用户", Message = "这是一条评论。", ShowDivider = false }],
        };
        RenderSingleCard($"comment-{name}-{width}", () => new CommentCard { Width = width, DataContext = model },
            useHostScaling: true, verifyLayout: card =>
            {
                var hint = card.FindControl<TextBlock>("ActionHint")!;
                var hasHint = expectedHint.Length > 0;
                if (hint.IsEffectivelyVisible != hasHint)
                    throw new InvalidOperationException($"Unexpected pagination hint visibility: {name}.");
                var showPage = hasMore || page > 1;
                if (card.FindControl<Border>("PageBadge")!.IsEffectivelyVisible != showPage)
                    throw new InvalidOperationException($"Unexpected page badge visibility: {name}.");
                if (card.FindControl<Avalonia.Controls.Shapes.Path>("HintIcon")!.IsEffectivelyVisible != (hasHint && !showPage))
                    throw new InvalidOperationException($"Unexpected hint icon visibility: {name}.");
                var summary = card.FindControl<TextBlock>("CommentSummary")!;
                ValidateLabel(summary, model.FooterText);
                if (hasHint)
                {
                    var list = card.FindControl<ItemsControl>("CommentList")!;
                    var badge = card.FindControl<Border>("ActionHintBadge")!;
                    var hintTop = ValidateLabel(hint, expectedHint).Y;
                    if (list.TranslatePoint(default, card) is not { } listOrigin || hintTop + hint.Bounds.Height > listOrigin.Y)
                        throw new InvalidOperationException("Pagination hint is not above the comments.");
                    if (hint.TranslatePoint(default, badge) is not { } inset ||
                        inset.X < badge.Padding.Left - 0.5 || inset.Y < badge.Padding.Top - 0.5 ||
                        inset.X + hint.Bounds.Width > badge.Bounds.Width - badge.Padding.Right + 0.5 ||
                        inset.Y + hint.Bounds.Height > badge.Bounds.Height - badge.Padding.Bottom + 0.5)
                        throw new InvalidOperationException($"Action hint overflows its badge: {name}, width {width}.");
                    if (badge.TranslatePoint(default, card) is not { } badgeOrigin ||
                        Math.Abs(badgeOrigin.X) > 0.5 || Math.Abs(badgeOrigin.Y) > 0.5 ||
                        Math.Abs(badge.Bounds.Width - card.Bounds.Width) > 0.5 ||
                        width == 145 && hasGif && hint.TextLayout.TextLines.Count < 2)
                        throw new InvalidOperationException($"Action hint bar does not fit the card: {name}, width {width}.");
                }

                Point ValidateLabel(TextBlock label, string expected)
                {
                    if (!label.IsEffectivelyVisible || label.Text != expected || label.Bounds.Width <= 0 ||
                        label.TranslatePoint(default, card) is not { } origin ||
                        origin.X < 0 || origin.X + label.Bounds.Width > card.Bounds.Width + 0.5 ||
                        label.TextLayout.TextLines.Any(line => line.Width > label.Bounds.Width + 0.5))
                        throw new InvalidOperationException($"Comment card text does not fit: {name}, width {width}.");
                    return origin;
                }
            });
    }
    Console.WriteLine("Comment card pagination hint visibility and layout checks passed.");
    return;
}

if (preview == "--bilibili-live")
{
    if (paths.Length != 4)
        throw new ArgumentException("用法：--bilibili-live [输出目录] [封面] [头像] [头像框]");
    using var cover = new Bitmap(paths[1]);
    using var avatar = AvatarBitmapResizer.DecodeFile(paths[2], 32, AvatarBitmapResizer.DefaultDpi * 2);
    using var pendant = AvatarBitmapResizer.DecodeFile(paths[3], 56, AvatarBitmapResizer.DefaultDpi * 2);
    var media = new ParsedMedia
    {
        ProviderId = "bilibili-live", ProviderName = "Bilibili", MediaId = "123456", Kind = ParsedMediaKind.Live,
        Title = "直播预览", AuthorName = "主播",
        Attributes = new Dictionary<string, string>
        {
            ["room_id"] = "123456", ["live_status"] = "1", ["audience_count"] = "1234", ["guard_count"] = "398", ["duration"] = "01:50:00",
        },
    };
    var liveRenderer = typeof(MediaCard).Assembly.GetType("MyParser.Provider.BiliBili.BilibiliMediaCardRenderer", true)!;
    var model = liveRenderer.GetMethod("CreateLiveViewModel", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [media, cover, avatar, pendant]);
    RenderSingleCard("bilibili-live", () => new MediaCard { DataContext = model }, useHostScaling: true);
    return;
}

if (preview == "--douyin-music")
{
    if (paths.Length is < 3 or > 5)
        throw new ArgumentException("用法：--douyin-music [输出目录] [音乐ID] [详情JSON] [可选封面] [可选头像]");
    using var document = JsonDocument.Parse(File.ReadAllBytes(paths[2]));
    using var cover = paths.ElementAtOrDefault(3) is { } coverPath ? new Bitmap(coverPath) : null;
    using var avatar = paths.ElementAtOrDefault(4) is { } avatarPath ? AvatarBitmapResizer.DecodeFile(avatarPath, 32) : null;
    var assembly = typeof(DouyinParseProvider).Assembly;
    var parser = assembly.GetType("MyParser.Provider.Douyin.Services.DouyinMusicService", throwOnError: true)!;
    var result = (DouyinParseResult)parser.GetMethod("ParseDetail", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [document.RootElement, paths[1]])!;
    var media = (ParsedMedia)typeof(DouyinParseProvider).GetMethod("MapMusic", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [result, result.StandaloneMusic])!;
    var rendererType = assembly.GetType("MyParser.Provider.Douyin.DouyinMediaCardRenderer", throwOnError: true)!;
    var model = rendererType.GetMethod("CreateViewModel", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [media, cover, avatar]);
    RenderSingleCard("douyin-music", () => new MediaCard { DataContext = model });
    return;
}

string[] FailurePreviews =
[
    "--bilibili-failure", "--bilibili-video-unavailable", "--bilibili-login-required", "--bilibili-media-delivery",
    "--douyin-failure", "--douyin-content-unavailable", "--douyin-login-required", "--douyin-media-delivery",
    "--generic-media-delivery", "--heybox-failure", "--weixin-channels-failure",
];

ProviderFailureCardViewModel FailureModel(string failurePreview)
{
    var isDouyin = failurePreview.StartsWith("--douyin-", StringComparison.Ordinal);
    var unavailable = failurePreview.EndsWith("-unavailable", StringComparison.Ordinal);
    var loginRequired = failurePreview.EndsWith("-login-required", StringComparison.Ordinal);
    var otherProvider = failurePreview switch
    {
        "--generic-media-delivery" => "网易云音乐",
        "--heybox-failure" => "小黑盒",
        "--weixin-channels-failure" => "微信视频号",
        _ => null,
    };
    var isGeneric = otherProvider is not null;
    var illustration = ProviderFailureCard.LoadIllustration(isDouyin, unavailable, loginRequired, isGeneric);
    return failurePreview.EndsWith("-media-delivery", StringComparison.Ordinal)
        ? new ProviderFailureCardViewModel(illustration, isDouyin, "媒体发送",
            isGeneric ? "音频投递失败" : "视频发送到QQ失败",
            isGeneric ? "音频已下载，但未能完成编码或发往QQ。" : "视频已准备好，但消息发送失败。",
            isGeneric ? "诊断码：MEDIA-AUDIO" : "诊断码：MEDIA-SEND", otherProvider)
        : (isDouyin, unavailable, loginRequired) switch
    {
        (_, _, _) when isGeneric => new ProviderFailureCardViewModel(illustration, false, "作品解析",
            "解析失败", "未能读取完整的作品信息。", "可尝试重新发送完整链接。", otherProvider),
        (_, _, true) => new ProviderFailureCardViewModel(illustration, isDouyin, "登录状态",
            isDouyin ? "抖音登录态不可用" : "B 站登录态不可用", "解析此内容需要登录。",
            isDouyin ? "请联系管理员检查抖音 Cookie。" : "请联系管理员检查 B 站 Cookie。"),
        (true, true, _) => new ProviderFailureCardViewModel(illustration, true, "作品状态", "作品已失效",
            "抖音作品页面已无法访问。", "请检查原链接。"),
        (true, false, _) => new ProviderFailureCardViewModel(illustration, true, "作品解析", "未能解析抖音内容",
            "插件未能读取完整的作品信息。", "可尝试重新发送完整链接。"),
        (false, true, _) => new ProviderFailureCardViewModel(illustration, false, "作品状态", "视频已失效",
            "视频不存在或当前不可见。", "请检查原链接。"),
        _ => new ProviderFailureCardViewModel(illustration, false, "播放接口", "没有找到可用播放流",
            "已识别视频，但未获取到播放流。", "请在 B 站确认能否播放。"),
    };
}

if (preview is not null && FailurePreviews.Contains(preview))
{
    var model = FailureModel(preview);
    using (model.Illustration)
        RenderSingleCard(preview[2..], () => new ProviderFailureCard { DataContext = model });
    return;
}

void RenderSingleCard(string fileName, Func<UserControl> createCard, bool useHostScaling = false,
    Action<UserControl>? verifyLayout = null, double dpi = 192)
{
    foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
    {
        var card = createCard();
        card.FontFamily = fontFamily;
        var root = new ThemeVariantScope { RequestedThemeVariant = theme, Child = card };
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var viewbox = new Viewbox { Stretch = Stretch.Fill, Child = host };
        if (useHostScaling) host.Children.Add(root);
        var window = useHostScaling
            ? new Window { Content = viewbox, Width = 1, Height = 1 }
            : new Window { Content = root, SizeToContent = SizeToContent.WidthAndHeight };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        root.Measure(Size.Infinity);
        root.Arrange(new Rect(root.DesiredSize));
        verifyLayout?.Invoke(card);
        var size = root.Bounds.Size;
        var scale = dpi / 96;
        var pixels = new PixelSize((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale));
        if (useHostScaling)
        {
            card.Width = host.Width = size.Width;
            card.Height = host.Height = size.Height;
            window.Width = size.Width;
            window.Height = size.Height;
            host.Measure(size);
            host.Arrange(new Rect(size));
            window.Measure(size);
            window.Arrange(new Rect(size));
            window.UpdateLayout();
            viewbox.Width = window.Width = pixels.Width;
            viewbox.Height = window.Height = pixels.Height;
            var target = new Size(pixels.Width, pixels.Height);
            viewbox.Measure(target);
            viewbox.Arrange(new Rect(target));
            window.UpdateLayout();
        }
        using var bitmap = new RenderTargetBitmap(pixels, useHostScaling ? new Vector(96, 96) : new Vector(dpi, dpi));
        bitmap.Render(useHostScaling ? viewbox : root);
        var file = Path.Combine(output, $"{fileName}-{(theme == ThemeVariant.Light ? "light" : "dark")}.png");
        bitmap.Save(file);
        Console.WriteLine($"{file} {size}");
        window.Close();
    }
}

var landscape = new Bitmap(Path.Combine(assets, "background.png"));
// 仓库里只有横图，竖图从横图中间裁出来。
var vertical = Portrait(landscape);
var albumArt = new Bitmap(Path.Combine(assets, "avatar.jpg"));
Bitmap Avatar(double size) => AvatarBitmapResizer.DecodeFile(Path.Combine(assets, "avatar.jpg"), size);
var now = DateTimeOffset.Now;

MediaContentBlock Comment(string user, string text, long likes, long replies, TimeSpan ago, string ip, bool author = false,
    params (string User, string Text, bool Author)[] subReplies) => CommentWithImages(user, text, likes, replies, ago, ip, author,
        subReplies.Select(reply => (reply.User, reply.Text, reply.Author, (string?)null)).ToArray());

MediaContentBlock CommentWithImages(string user, string text, long likes, long replies, TimeSpan ago, string ip, bool author,
    (string User, string Text, bool Author, string? ImageUrl)[] subReplies) => new()
{
    Kind = MediaContentKind.Text, Text = text, Caption = user,
    Attributes = new Dictionary<string, string>
    {
        ["category"] = "comment", ["likes"] = likes.ToString(), ["replies"] = replies.ToString(),
        ["created"] = (now - ago).ToUnixTimeSeconds().ToString(), ["ip"] = ip, ["is_author"] = author.ToString(),
        [CommentReplies.AttributeName] = CommentReplies.Encode(subReplies
            .Select(reply => new CommentReplyPreview { UserName = reply.User, Text = reply.Text, IsAuthor = reply.Author, ImageUrl = reply.ImageUrl }).ToArray()),
    },
};

IReadOnlyList<CommentCardItem> Items(IEnumerable<(MediaContentBlock Block, bool Avatar, Bitmap? Image)> rows) =>
    ItemsWithReplyImages(rows.Select(row => (row.Block, row.Avatar, row.Image, (IReadOnlyList<Bitmap?>?)null)));

IReadOnlyList<CommentCardItem> ItemsWithReplyImages(IEnumerable<(MediaContentBlock Block, bool Avatar, Bitmap? Image, IReadOnlyList<Bitmap?>? ReplyImages)> rows)
{
    var list = rows.ToArray();
    // 演示数据：带图的评论补一个占位地址，让取图编号与线上规则一致（编号只看数据里有没有图片地址）。
    var blocks = list.Select(row => row.Image is null ? row.Block : row.Block with
    {
        Attributes = new Dictionary<string, string>(row.Block.Attributes) { ["image_url"] = "https://example.invalid/comment.jpg" },
    }).ToArray();
    var numbers = CommentImageNumbering.Number(blocks);
    return list.Select((row, index) => CommentCardLoader.CreateItem(blocks[index], index, row.Avatar ? Avatar(30) : null, row.Image, now, row.ReplyImages, numbers)).ToArray();
}

var biliComments = new CommentCardViewModel
{
    Platform = MediaCardPlatform.Bilibili, Cover = landscape,
    HasMoreComments = true, PageNumber = 2,
    SourceTitle = "最新证据表明dream使用了新型空气动力学鞘翅", CountText = "热评 4", SourceMeta = "共 3,412 条评论",
    Comments = Items([
        (Comment("强走药大葱", "置顶一下：mod 和地图链接都在简介里，1.16.4 fabric 版本，别下错了[doge]", 2306, 87, TimeSpan.FromHours(5), "IP属地：安徽", author: true), true, null),
        (Comment("鞘翅物理学家", "我宣布这是 MCC 史上最离谱的一次飞行，速度曲线完全不符合原版的阻力模型，建议直接送去做风洞实验。", 15832, 432, TimeSpan.FromDays(2), "IP属地：广东", false,
            ("强走药大葱", "风洞已经在造了，下期见", true),
            ("红石工程师", "我算了一下，这个速度至少需要三倍于原版的推力，除非他偷偷装了烟花加速器，而且是那种无限续航的版本", false)), true, null),
        (Comment("今天也要早睡", "附一张我复现的轨迹图", 912, 12, TimeSpan.FromDays(3), "IP属地：上海"), false, landscape),
        (Comment("路过的小透明", "前排", 3, 0, TimeSpan.FromMinutes(12), "IP属地：北京"), true, null),
    ]),
};
var douyinComments = new CommentCardViewModel
{
    Platform = MediaCardPlatform.Douyin, Cover = vertical,
    SourceTitle = "敲虾真的太好吃了！一口下去全是弹弹的虾肉 #美食 #家常菜", CountText = "热评 3", SourceMeta = "共 3,412 条评论",
    Comments = ItemsWithReplyImages([
        (CommentWithImages("干饭人小王", "看饿了，明天就去菜市场买虾！请问用的是什么淀粉呀？", 12603, 236, TimeSpan.FromHours(20), "浙江", false,
            [("小厨娘", "土豆淀粉就行，玉米淀粉也可以", true, null), ("干饭人小王", "[图片]", false, "https://example.invalid/reply.gif")]),
            true, null, [null, Tile(vertical)]),
        (Comment("小厨娘", "用的是土豆淀粉哦～敲的时候力度要轻，不然容易破", 8840, 41, TimeSpan.FromHours(19), "浙江", author: true), true, null, null),
        (Comment("夜宵研究所", "做出来了！虽然有点丑但是真的很弹", 1204, 9, TimeSpan.FromDays(9), "四川"), true, vertical, null),
    ]),
};

// 演示 GIF 角标：B 站第 3 楼的图按 GIF 显示（抖音回复图的地址本身是 .gif）。
biliComments.Comments[2].IsGif = true;

if (preview == "--comments")
{
    RenderSingleCard("bilibili-comments", () => new CommentCard { DataContext = biliComments });
    RenderSingleCard("douyin-comments", () => new CommentCard { DataContext = douyinComments });
    return;
}

var lrc = "[00:00.00]作词 : 格瑞普\n[00:01.00]作曲 : 格瑞普\n[00:02.00]编曲 : 某某\n[00:03.00]混音 : 某某\n" +
          "[00:12.10]妄想のステップ刻んで、キミのハートにフルコン\n[00:18.40]響けメロディ、夜空を突き抜けて\n[00:24.00]指先が紡ぐ奇跡、誰も止められない\n" +
          "[00:30.50]夢のステージへ、もう一度手を伸ばして\n[00:36.20]光の波に乗って\n[00:41.00]キミと二人で\n[00:46.00]まだ終わらない\n[00:51.00]この歌を\n[00:56.00]もう一度\n[01:01.00]届けたい\n[01:06.00]最後の一行";
var tlrc = "[by:译者]\n[00:12.10]踏着妄想的舞步，向你的心打出全连\n[00:18.40]响彻吧旋律，穿透夜空\n[00:24.00]指尖编织的奇迹，谁也无法阻止\n[00:30.50]向着梦想的舞台，再一次伸出手\n[00:36.20]乘着光之波浪\n[00:41.00]和你两个人";
var (lines, credits) = NetEaseMusicCardViewModel.ParseLyrics(lrc, tlrc, 10);
var music = new NetEaseMusicCardViewModel
{
    Cover = albumArt, Avatar = Avatar(92), Title = "电波妄想美少女Q", Artists = "格瑞普喵 / 示例歌手", Album = "MuseDash 特别集",
    DurationText = "3:45", Credits = credits, Lyrics = lines,
};
var (noLines, noCredits) = NetEaseMusicCardViewModel.ParseLyrics("", "", 10);
var musicEmpty = new NetEaseMusicCardViewModel
{
    Cover = landscape, Avatar = null, Title = "没有封面也没有歌词的纯音乐", Artists = "未知歌手", Album = "",
    DurationText = "", Credits = noCredits, Lyrics = noLines,
};


MediaCardViewModel Wx(Bitmap cover, string title, string desc, string[] tags, bool avatar) => new()
{
    Platform = MediaCardPlatform.WeixinChannels, Cover = cover, Avatar = avatar ? Avatar(32) : null,
    BadgeText = "1:24", BadgeIcon = MediaCardIcons.Play, Title = title, Meta = "2026-11-25 20:14 发布 · 视频",
    Description = desc, DescriptionMaxLines = 6, Tags = tags,
    Metrics = [new(MediaCardIcons.Heart, "点赞", "1.2万"), new(MediaCardIcons.Comment, "评论", "368"),
               new(MediaCardIcons.Star, "收藏", "2,301"), new(MediaCardIcons.Share, "转发", "856")],
    ExtraText = "", AuthorName = "山野日记", AuthorMeta = "",
};
var wxLand = Wx(landscape, "周末去山里露营，拍到了一整晚的星空，银河真的肉眼可见！", "", ["#露营", "#星空", "#治愈"], true);
var wxTall = Wx(vertical, "敲虾真的太好吃了", "土豆淀粉 + 轻轻敲，弹到飞起", [], false);
var hbFull = new HeyboxCardViewModel
{
    Cover = landscape, Avatar = Avatar(72), AuthorName = "盒友小黑", MetaText = "3 小时前 · 图文",
    Title = "《艾尔登法环》DLC 全 Boss 无伤攻略合集，附配装思路和每个阶段的安全输出窗口",
    Description = "整理了一周，所有 Boss 的出招前摇和安全窗口都标出来了，新手照着打也能过。评论区可以交流配装。",
    Topics = ["艾尔登法环", "攻略", "黄金树之影"], ImageCountText = "12", VideoCountText = "1",
    Stats = HeyboxCardViewModel.CreateStats("34210", "1208", "876", "213"),
};
var hbBare = new HeyboxCardViewModel
{
    Cover = null, Avatar = null, AuthorName = "路过的盒友", MetaText = "帖子",
    Title = "有没有人一起开黑？", Description = "", Topics = [], ImageCountText = "", VideoCountText = "",
    Stats = HeyboxCardViewModel.CreateStats("88", "3", "", "5"),
};
if (preview == "--heybox-cover")
{
    var textOnly = new HeyboxCardViewModel
    {
        Cover = null, Avatar = Avatar(64), AuthorName = "盒友小黑", MetaText = "06-01 · 文章",
        Title = "周末游戏长文：从开场到结局的体验记录",
        Description = "整理了最近玩过的作品，也记下了各自最有意思的章节和场景。想找一款适合周末慢慢玩的游戏，可以从这篇开始。",
        Topics = ["游戏综合区"], ImageCountText = "117", VideoCountText = "",
        Stats = HeyboxCardViewModel.CreateStats("0", "1571", "3237", "189"),
    };
    RenderSingleCard("heybox-cover", () => new HeyboxCard { DataContext = hbFull }, useHostScaling: true);
    RenderSingleCard("heybox-cover-no-image", () => new HeyboxCard { DataContext = textOnly }, useHostScaling: true);
    return;
}
var hbArticle = new HeyboxArticleDocumentViewModel
{
    Cover = landscape, Avatar = Avatar(72), AuthorName = "盒友小黑", MetaText = "2026-11-25 20:14 发布",
    Title = "《黑神话：悟空》全收集路线整理：每一章的隐藏 Boss 与珍玩位置",
    Topics = ["黑神话悟空", "攻略", "全收集"],
    Stats = HeyboxCardViewModel.CreateStats("34210", "1208", "876", "213"),
    Blocks =
    [
        HeyboxArticleBlockViewModel.Paragraph("整理了一周，按章节顺序把隐藏 Boss 和珍玩都标出来了。照着路线走可以一次拿全，不用回头跑图。文末附了每一章的装备推荐。"),
        HeyboxArticleBlockViewModel.Heading("第一回 · 火照黑云", 2),
        HeyboxArticleBlockViewModel.Paragraph("开局先别急着推主线，土地庙右侧的小路可以绕到广智的背后，打完以后能直接拿到第一件珍玩。"),
        HeyboxArticleBlockViewModel.Picture(vertical, "土地庙右侧小路入口"),
        HeyboxArticleBlockViewModel.Quote("提示：隐藏 Boss 只在白天出现，夜里过去会扑空。"),
        HeyboxArticleBlockViewModel.Heading("第二回 · 风起黄昏", 2),
        HeyboxArticleBlockViewModel.Paragraph("沙国的地图很大，建议先把三个土地庙都点亮再开始收集。"),
        HeyboxArticleBlockViewModel.Video("https://video.xiaoheihe.cn/example/route-chapter2.mp4"),
    ],
};
var hbArticleBare = new HeyboxArticleDocumentViewModel
{
    Cover = null, Avatar = null, AuthorName = "路过的盒友", MetaText = "", Topics = [],
    Title = "一段没有封面也没有图的短文", Stats = HeyboxCardViewModel.CreateStats("120", "4", "", ""),
    Blocks = [HeyboxArticleBlockViewModel.Paragraph("就一句话。")],
};

if (preview == "--heybox-article")
{
    RenderSingleCard("heybox-article", () => new HeyboxArticleDocument { DataContext = hbArticle }, useHostScaling: true);
    RenderSingleCard("heybox-article-no-cover", () => new HeyboxArticleDocument { DataContext = hbArticleBare }, useHostScaling: true);
    return;
}

var renderer = typeof(BiliArticleDocumentViewModel).Assembly.GetType("MyParser.Provider.BiliBili.BilibiliMediaCardRenderer", true)!;
MediaCardViewModel Invoke(string method, params object?[] a) =>
    (MediaCardViewModel)renderer.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, a)!;
ParsedMedia Media(string provider, string title, string? author, string? desc, string[] tags, Dictionary<string, string> attrs, ParsedMediaKind kind = ParsedMediaKind.Video) => new()
{
    ProviderId = provider, ProviderName = "Bilibili", MediaId = "BV1xx", SourceUrl = "https://www.bilibili.com", Title = title,
    AuthorName = author, Description = desc, Tags = tags.ToList(), Kind = kind, Attributes = attrs,
};

var biliVideo = Invoke("CreateVideoViewModel", Media("bilibili", "【4K】用 Avalonia 渲染一张会呼吸的卡片", "某某UP主", "毛玻璃、渐进模糊、平台配色，一次讲清楚。", ["科技", "教程"],
    new() { ["duration_seconds"] = "754", ["views"] = "1480000", ["likes"] = "26000", ["coins"] = "7305", ["favorites"] = "9142",
        ["publish_timestamp"] = DateTimeOffset.Now.AddDays(-2).ToUnixTimeSeconds().ToString(), ["category"] = "科技", ["author_location"] = "云南" }),
    landscape, Avatar(32), null);
var bangumi = Invoke("CreateBangumiViewModel", Media("bilibili-bangumi", "葬送的芙莉莲", "哔哩哔哩番剧",
    "勇者一行人打倒了魔王，迎来了和平。作为勇者队伍一员的精灵魔法使芙莉莲，在与同伴们告别后，开始了一段了解人类的旅程。", ["奇幻", "冒险"],
    new() { ["pages"] = "28", ["requested_page"] = "3", ["publish"] = "已完结, 全28话", ["play_count"] = "523000000",
        ["follow_count"] = "11200000", ["rating_score"] = "9.9", ["rating_count"] = "1830000", ["episode_title"] = "第3话 杀人魔法" }),
    landscape, MediaCardViewModel.BilibiliBangumiAvatar);
var live = Invoke("CreateLiveViewModel", Media("bilibili-live", "【歌回】深夜杂谈 + 点歌，来聊聊天吧～", "这是一个名字特别特别长的主播用来测试截断效果", null, ["唱见", "杂谈"],
    new() { ["live_status"] = "1", ["room_id"] = "21452505", ["parent_area"] = "虚拟主播", ["area"] = "虚拟日常",
        ["live_start"] = DateTimeOffset.Now.AddHours(-2.3).ToString("O"), ["duration"] = TimeSpan.FromMinutes(138.4).ToString(),
        ["watched_count"] = "48211", ["audience_count"] = "3120" }), vertical, Avatar(32), null);
var douyin = new MediaCardViewModel
{
    Platform = MediaCardPlatform.Douyin, Cover = vertical, Avatar = Avatar(32), BadgeText = "0:42", BadgeIcon = MediaCardIcons.Play,
    Title = "敲虾真的太好吃了！一口下去全是弹弹的虾肉", Meta = "2026-11-26 发布", Description = "", Tags = ["#美食", "#家常菜"],
    Metrics = [new(MediaCardIcons.Heart, "点赞", "12.6万"), new(MediaCardIcons.Comment, "评论", "3,412"), new(MediaCardIcons.Star, "收藏", "8,840"), new(MediaCardIcons.Share, "分享", "1,204")],
    AuthorName = "小厨娘", AuthorMeta = "IP属地：浙江",
};
var biliArticle = new BiliArticleDocumentViewModel
{
    Cover = landscape, Avatar = Avatar(40), AuthorName = "技术宅小明", AuthorMeta = "12.3万粉丝", MetaText = "2026-11-27 发布 · 3,560 字",
    KindText = "专栏", Title = "从零开始的 Avalonia 卡片渲染：毛玻璃、渐进模糊与平台配色", Tags = ["#科技", "#教程"],
    Blocks =
    [
        BiliArticleBlockViewModel.Paragraph("这篇专栏整理了做解析卡片时踩过的坑。卡片的底色取自封面模糊，再叠一层平台双色调。"),
        BiliArticleBlockViewModel.Heading("一、渐进模糊", 2),
        BiliArticleBlockViewModel.Paragraph("清晰层和模糊层叠在一起，模糊层只在下半部分逐渐出现。"),
        BiliArticleBlockViewModel.Quote("提示：BoxShadow 和 BackdropEffect 叠用在 2x 渲染下会错位。"),
    ],
};

var dynamic = new BiliDynamicCardViewModel
{
    Avatar = Avatar(40), AuthorName = "某个UP主", AuthorMeta = "2026-11-26 14:28 · 示例认证账号",
    Text = "【作品推荐】今天整理了一组新画的插图，配色参考了冬天傍晚的天空。最后一张是线稿，欢迎在评论区说说你最喜欢哪一张～",
    Images = [Tile(landscape), Tile(vertical), Tile(albumArt), Tile(landscape)], ImageCount = 4,
    Metrics = [new(MediaCardIcons.Share, "转发", "88"), new(MediaCardIcons.Comment, "评论", "58"), new(MediaCardIcons.ThumbUp, "点赞", "3,144")],
};
var forwardLong = new ForwardLongImageViewModel
{
    Platform = MediaCardPlatform.Douyin, Title = "抖音图文：敲虾真的太好吃了", Subtitle = "共 2 张图片 · 另有 1 个视频",
    Items = [new ForwardLongImageItem { Text = "土豆淀粉 + 轻轻敲，弹到飞起" }, new ForwardLongImageItem { Image = vertical }, new ForwardLongImageItem { Image = landscape }],
};
// ===== 抖音：音乐 / 图文（走线上渲染器的 CreateViewModel） =====
var douyinRenderer = typeof(DouyinArticleDocument).Assembly.GetType("MyParser.Provider.Douyin.DouyinMediaCardRenderer", throwOnError: true)!;
MediaCardViewModel DouyinCard(ParsedMedia media, Bitmap? cover, Bitmap? avatar) =>
    (MediaCardViewModel)douyinRenderer.GetMethod("CreateViewModel", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [media, cover, avatar])!;
var douyinMusic = DouyinCard(new ParsedMedia
{
    ProviderId = "douyin", ProviderName = "抖音", MediaId = "7301234567890123456", Kind = ParsedMediaKind.Track,
    Title = "@小厨娘创作的原声", AuthorName = "小厨娘",
    Assets = [new MediaAsset { Kind = MediaAssetKind.Audio, Url = "https://example.invalid/sound.mp3" }],
    Attributes = new Dictionary<string, string>
    {
        ["music_is_original_sound"] = "true", ["duration_ms"] = "42000", ["music_album"] = "敲虾日记",
        ["music_artists"] = "小厨娘", ["music_user_count"] = "12603", ["music_collect_count"] = "884", ["music_material_use_count"] = "37",
    },
}, albumArt, Avatar(32));
var douyinGallery = DouyinCard(new ParsedMedia
{
    ProviderId = "douyin", ProviderName = "抖音", MediaId = "7309876543210987654", Kind = ParsedMediaKind.Gallery,
    Title = "周末去山里露营，拍到了一整晚的星空", AuthorName = "山野日记", Tags = ["露营", "星空"],
    Assets = Enumerable.Range(0, 6).Select(i => new MediaAsset { Kind = MediaAssetKind.Image, Url = $"https://example.invalid/{i}.jpg" }).ToArray(),
    Attributes = new Dictionary<string, string>
    {
        ["create_time"] = DateTimeOffset.Now.AddDays(-1).ToUnixTimeSeconds().ToString(), ["likes"] = "58210", ["comments"] = "1204",
        ["collects"] = "9932", ["shares"] = "2210", ["author_followers"] = "352000", ["author_region"] = "IP属地：云南",
        ["music_title"] = "夏夜晚风", ["music_author"] = "某某乐队",
    },
}, landscape, Avatar(32));

// ===== 抖音长文章（与线上一致：复用小黑盒文章模型，换抖音品牌） =====
var douyinArticle = new HeyboxArticleDocumentViewModel
{
    BrandName = "抖音", FooterText = "抖音 · douyin", BrandIcon = MediaCardIcons.DouyinNote, KindText = "文章",
    Cover = vertical, Avatar = Avatar(72), AuthorName = "小厨娘", MetaText = "2026-11-26 19:30 发布",
    Title = "敲虾的完整做法：从挑虾到出锅的每一个细节", Topics = ["#美食", "#家常菜", "#教程"],
    Stats = HeyboxCardViewModel.CreateStats(string.Empty, "126000", "8840", "3412"),
    Blocks =
    [
        HeyboxArticleBlockViewModel.Paragraph("很多人问敲虾为什么会破，其实关键是淀粉和力度。这篇把每一步都拆开讲清楚。"),
        HeyboxArticleBlockViewModel.Heading("一、挑虾", 2),
        HeyboxArticleBlockViewModel.Paragraph("选个头均匀的鲜虾，去头去壳留尾巴，开背挑掉虾线。"),
        HeyboxArticleBlockViewModel.Picture(landscape, "开背后的虾"),
        HeyboxArticleBlockViewModel.Quote("提示：一定要用土豆淀粉，玉米淀粉也可以，但口感会差一点。"),
    ],
};

// ===== X / Twitter =====
var xCard = new XCardViewModel
{
    Cover = landscape, Avatar = Avatar(40), HasCover = true, ShowCoverPlaceholder = false, HasAvatar = true, ShowAvatarPlaceholder = false,
    Verified = true, DisplayName = "Avalonia UI", ScreenName = "@AvaloniaUI", PublishTime = "2026-11-25 20:14", KindText = "图集", MediaPage = "1/4",
    Description = "New release is out! Faster text layout, better headless rendering and a lot of bug fixes. 🎉",
    ReplyCount = "128", RetweetCount = "1,024", LikeCount = "8.6万", ViewCount = "120万", SourceUrl = "x.com/AvaloniaUI/status/2108127977871733092",
};
var xCardBare = new XCardViewModel
{
    HasCover = false, ShowCoverPlaceholder = true, HasAvatar = false, ShowAvatarPlaceholder = true,
    DisplayName = "路过的用户", ScreenName = "@someone", PublishTime = "2026-11-26 08:00", KindText = "推文", MediaPage = string.Empty,
    Description = "一条没有图也没有头像的纯文字推文。", ReplyCount = "0", RetweetCount = "0", LikeCount = "3", ViewCount = "56",
    SourceUrl = "x.com/someone/status/1",
};

// ===== 通用兜底卡片（没有专属渲染器的平台，internal，用反射构造） =====
var pluginAssembly = typeof(CommentCard).Assembly;
var genericCardType = pluginAssembly.GetType("Shirobot.Plugin.MyParser.Views.GenericMediaCard", throwOnError: true)!;
var genericModelType = pluginAssembly.GetType("Shirobot.Plugin.MyParser.Views.GenericMediaCardViewModel", throwOnError: true)!;
object GenericModel(ParsedMedia media, Bitmap? cover) =>
    genericModelType.GetMethod("Create", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [media, cover])!;
Control GenericCard(object model)
{
    var card = (Control)Activator.CreateInstance(genericCardType)!;
    card.DataContext = model;
    return card;
}
var generic = GenericModel(new ParsedMedia
{
    ProviderId = "example", ProviderName = "示例平台", MediaId = "demo", Kind = ParsedMediaKind.Video,
    Title = "没有专属卡片的平台会用这张兜底卡", AuthorName = "某某作者",
    Description = "专属卡片渲染失败时也会回退到这里：展示标题、作者、简介与常见计数，内部字段不会上卡。",
    Tags = ["示例", "兜底卡片"],
    Attributes = new Dictionary<string, string>
    {
        ["duration_seconds"] = "754", ["views"] = "120000", ["likes"] = "8640", ["comments"] = "312",
        ["publish_time"] = "2026-11-25T20:14:00+08:00", ["aid"] = "114514", ["webid"] = "should-not-show",
    },
}, landscape);
var genericBare = GenericModel(new ParsedMedia
{
    ProviderId = "example", ProviderName = "示例平台", MediaId = "bare", Kind = ParsedMediaKind.Article,
    Title = "没有封面的内容",
}, null);

// ===== YouTube（Material Design 3，走线上渲染器的 CreateViewModel） =====
var youTubeRenderer = typeof(YouTubeCard).Assembly.GetType("MyParser.Provider.YouTube.YouTubeMediaCardRenderer", throwOnError: true)!;
YouTubeCardViewModel YouTube(ParsedMedia media, Bitmap? cover) =>
    (YouTubeCardViewModel)youTubeRenderer.GetMethod("CreateViewModel", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [media, cover])!;
var youTube = YouTube(new ParsedMedia
{
    ProviderId = "youtube", ProviderName = "YouTube", MediaId = "dQw4w9WgXcQ", Kind = ParsedMediaKind.Video,
    Title = "Avalonia 12 发布会完整回放：新的文本排版引擎、无头渲染改进与迁移指南", AuthorName = "Avalonia UI",
    Attributes = new Dictionary<string, string> { ["duration_seconds"] = "4350", ["likes"] = "86210", ["views"] = "1204355", ["video_quality"] = "2160p AV1", ["audio_quality"] = "160kbps AAC" },
}, landscape);
var youTubeBare = YouTube(new ParsedMedia
{
    ProviderId = "youtube", ProviderName = "YouTube", MediaId = "abcdefghijk", Kind = ParsedMediaKind.Video,
    Title = "封面和频道信息都没拿到的视频", Attributes = new Dictionary<string, string> { ["video_quality"] = "1080p AV1" },
}, null);

if (preview == "--youtube")
{
    using var wideCover = paths.ElementAtOrDefault(1) is { } widePath ? new Bitmap(widePath) : Resize(landscape, 640, 360);
    using var shortsCover = paths.ElementAtOrDefault(2) is { } shortsPath ? new Bitmap(shortsPath) : Resize(landscape, 405, 720);
    using var squareCover = Resize(landscape, 400, 400);
    foreach (var (name, cover, width, height) in new[]
             {
                 ("landscape", wideCover, 1280, 720), ("shorts", shortsCover, 720, 1280),
                 ("square", squareCover, 1080, 1080), ("shorts-fallback", wideCover, 720, 1280),
             })
    {
        var model = YouTube(new ParsedMedia
        {
            ProviderId = "youtube", ProviderName = "YouTube", MediaId = "ehVvnIU79pI", Kind = ParsedMediaKind.Video,
            Title = name.StartsWith("shorts") ? "錫蘭被小學生狂噴" : "完整封面展示：保留画面四周的全部内容",
            AuthorName = "示例频道", Attributes = new Dictionary<string, string> { ["duration_seconds"] = "27", ["views"] = "123456" },
            Assets = [new MediaAsset { Kind = MediaAssetKind.Video, Url = "https://example.invalid/video.mp4", Width = width, Height = height }],
        }, cover);
        RenderSingleCard("youtube-" + name, () => new YouTubeCard { DataContext = model }, useHostScaling: true,
            verifyLayout: card => VerifyYouTubeCoverLayout(card, (double)width / height));
    }
    RenderSingleCard("youtube-bare", () => new YouTubeCard { DataContext = youTubeBare }, useHostScaling: true,
        verifyLayout: card => VerifyYouTubeCoverLayout(card, 16d / 9));
    Console.WriteLine("YouTube Cover_FullyVisible and Shorts_UsesNineBySixteen layout verification passed (light/dark).");
    return;
}

void VerifyYouTubeCoverLayout(UserControl card, double expectedRatio)
{
    var cover = card.FindControl<Border>("CoverFrame")!;
    var content = card.FindControl<Border>("ContentPanel")!;
    if (Math.Abs(cover.Bounds.Width / cover.Bounds.Height - expectedRatio) > 0.001)
        throw new InvalidOperationException("YouTube cover frame does not match the video aspect ratio.");
    if (card.FindControl<Image>("CoverImage")!.Stretch != Stretch.Uniform)
        throw new InvalidOperationException("YouTube cover must fit without cropping.");
    if (cover.TranslatePoint(default, card) is not { } coverTop || content.TranslatePoint(default, card) is not { } contentTop
        || contentTop.Y < coverTop.Y + cover.Bounds.Height - 0.5)
        throw new InvalidOperationException("YouTube content panel obscures the cover.");
}

// ===== 解析失败 / 发送失败卡片：每种一张 =====
var failureModels = FailurePreviews.Select(FailureModel).ToArray();
var failureColumns = failureModels.Chunk((failureModels.Length + 1) / 2)
    .Select(chunk => chunk.Select(model => (Func<Control>)(() => new ProviderFailureCard { DataContext = model })).ToArray())
    .ToArray();

// 第一行：各平台主卡片与评论；第二行：边界情况、文章长图与失败卡片。
var rows = new Func<Control>[][][]
{
    [
        [() => new MediaCard { DataContext = biliVideo }, () => new MediaCard { DataContext = live }],
        [() => new MediaCard { DataContext = bangumi }, () => new MediaCard { DataContext = douyin }],
        [() => new MediaCard { DataContext = douyinGallery }, () => new MediaCard { DataContext = douyinMusic }],
        [() => new MediaCard { DataContext = wxLand }, () => new MediaCard { DataContext = wxTall }],
        [() => new HeyboxCard { DataContext = hbFull }, () => new HeyboxCard { DataContext = hbBare }],
        [() => new NetEaseMusicCard { DataContext = music }, () => new NetEaseMusicCard { DataContext = musicEmpty }],
        [() => new XCard { DataContext = xCard }, () => new XCard { DataContext = xCardBare }],
        [() => new YouTubeCard { DataContext = youTube }, () => new YouTubeCard { DataContext = youTubeBare }],
        [() => GenericCard(generic), () => GenericCard(genericBare)],
        [() => new CommentCard { DataContext = biliComments }, () => new BiliDynamicCard { DataContext = dynamic }],
        [() => new CommentCard { DataContext = douyinComments }],
    ],
    [
        [() => new BiliArticleDocument { DataContext = biliArticle }],
        [() => new HeyboxArticleDocument { DataContext = hbArticle }, () => new HeyboxArticleDocument { DataContext = hbArticleBare }],
        [() => new DouyinArticleDocument { DataContext = douyinArticle }],
        [() => new ForwardLongImage { DataContext = forwardLong }],
        .. failureColumns,
    ],
};
foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
{
    var sections = new StackPanel { Spacing = 48, Margin = new Thickness(24) };
    foreach (var columns in rows)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
        foreach (var column in columns)
        {
            var stack = new StackPanel { Spacing = 24, VerticalAlignment = VerticalAlignment.Top };
            foreach (var f in column) stack.Children.Add(f());
            row.Children.Add(new ThemeVariantScope { RequestedThemeVariant = theme, Child = stack, VerticalAlignment = VerticalAlignment.Top });
        }
        sections.Children.Add(row);
    }
    var root = new Border { Background = new SolidColorBrush(Color.Parse(theme == ThemeVariant.Light ? "#D9DCE1" : "#15171C")), Child = sections };
    var window = new Window { Content = root, SizeToContent = SizeToContent.WidthAndHeight, FontFamily = fontFamily };
    window.Show();
    Dispatcher.UIThread.RunJobs();
    root.Measure(Size.Infinity);
    root.Arrange(new Rect(root.DesiredSize));
    var size = root.Bounds.Size;
    using var rtb = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(size.Width * 1.5), (int)Math.Ceiling(size.Height * 1.5)), new Vector(144, 144));
    rtb.Render(root);
    var file = Path.Combine(output, $"all-{(theme == ThemeVariant.Light ? "light" : "dark")}.png");
    rtb.Save(file);
    Console.WriteLine($"{file} {size}");
    window.Close();
}

Bitmap Tile(Bitmap source) => Resize(source, BiliDynamicCardViewModel.TileSizeFor(4), BiliDynamicCardViewModel.TileSizeFor(4));
// 演示横图的人物在偏右的位置，竖图往右裁才能框住人物。
Bitmap Portrait(Bitmap source) => Resize(source, 600, 900, AlignmentX.Right);

// 用 UniformToFill 把图片画进目标尺寸并裁切。
static Bitmap Resize(Bitmap source, double width, double height, AlignmentX alignment = AlignmentX.Center)
{
    var border = new Border
    {
        Width = width, Height = height,
        Background = new ImageBrush(source) { Stretch = Stretch.UniformToFill, AlignmentX = alignment },
    };
    border.Measure(new Size(width, height));
    border.Arrange(new Rect(0, 0, width, height));
    var bitmap = new RenderTargetBitmap(new PixelSize((int)width * 2, (int)height * 2), new Vector(192, 192));
    bitmap.Render(border);
    return bitmap;
}

static string FindRepositoryRoot()
{
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        if (File.Exists(Path.Combine(directory.FullName, "MyParser.slnx"))) return directory.FullName;
    throw new DirectoryNotFoundException("找不到仓库根目录（MyParser.slnx）。");
}

public sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
}
