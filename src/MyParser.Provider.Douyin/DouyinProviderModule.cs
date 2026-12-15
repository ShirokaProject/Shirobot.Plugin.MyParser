using Shirobot.Plugin.MyParser.Parsing;
using MyParser.Provider.Douyin.Parsing;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.MessageHandling;

namespace MyParser.Provider.Douyin;

[MyParserProvider("douyin")]
public sealed class DouyinProviderModule : MyParserProviderModuleBase, ICookieValidator, IProviderCookieStore, IProviderAutoParsePolicy, IProviderResultMessageClassifier, IProviderMediaCardRendererFactory, IProviderMediaPresentation
{
    public override string Id => "douyin";

    public override string DisplayName => "抖音";

    public IProviderMediaCardRenderer CreateMediaCardRenderer(ProviderCardRenderContext context) => new DouyinMediaCardRenderer(context);

    MediaPresentation IProviderMediaPresentation.Describe(ParsedMedia media, PluginConfig config)
    {
        if (media.Kind == ParsedMediaKind.Live)
            return new MediaPresentation
            {
                CoverCaption = $"📺 播放地址: {media.SourceUrl}",
                LiveReplayRank = config.IsDouyinLiveReplayEnabled() && media.Attributes.GetValueOrDefault("live_status") == "1"
                    ? static stream => -stream.CurrentQn : null,
            };

        var gallery = GalleryPresentation.FromMedia(media, config, "抖音图文", MediaCardPlatform.Douyin);

        return new MediaPresentation
        {
            CoverMode = media.Kind switch
            {
                ParsedMediaKind.Track => CoverMode.RenderWithoutImage,
                ParsedMediaKind.Gallery when gallery.ImageCount == 1 && gallery.LivePhotos.Count == 0 => CoverMode.Skip,
                _ => CoverMode.Default,
            },
            ForwardArticleTitle = media.Kind == ParsedMediaKind.Article ? "抖音文章" : null,
            SendArticleMusic = media.Kind == ParsedMediaKind.Article && media.Assets.Any(asset => asset.Kind == MediaAssetKind.Audio),
            Gallery = gallery,
            AudioReply = !config.DevelopmentMode && media.Kind == ParsedMediaKind.Track
                ? new AudioReplyPresentation(RefreshMissingAudio: true, AllowCoverVideo: true)
                : null,
        };
    }

    public IReadOnlyList<ProviderCookieDescriptor> CookieDescriptors =>
    [
        new(
            Id,
            DisplayName,
            "douyin.txt",
            cookie => MyParserRuntime.DouyinCookie = cookie,
            LooksLikeCookie,
            EmptyHint: "可在插件的 Cookie 管理页面保存，保存后立即生效。",
            InvalidHint: "请确保文件内容是浏览器 Request Headers 中 Cookie: 后面的完整值；未登录游客 Cookie 也可用，但至少需要包含 UIFID/UIFID_TEMP 或 ttwid 等浏览器安全态字段。")
    ];

    public override IReadOnlyList<IParseProvider> CreateProviders(PluginConfig config)
    {
        return [new DouyinParseProvider(new DouyinParser(config))];
    }

    public bool LooksLikeCookie(string cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie) || !cookie.Contains(';'))
        {
            return false;
        }

        // 抖音游客 Cookie 没有 sessionid，但 detail 接口签名依赖浏览器安全态。
        // 因此允许未登录游客 Cookie，只要包含 UIFID/UIFID_TEMP 或 ttwid 等关键字段。
        var hasLoginSession = cookie.Contains("sessionid=", StringComparison.OrdinalIgnoreCase)
                              && cookie.Contains("ttwid=", StringComparison.OrdinalIgnoreCase);
        var hasVisitorSecurityState = cookie.Contains("UIFID=", StringComparison.OrdinalIgnoreCase)
                                      || cookie.Contains("UIFID_TEMP=", StringComparison.OrdinalIgnoreCase)
                                      || cookie.Contains("ttwid=", StringComparison.OrdinalIgnoreCase)
                                      || cookie.Contains("x-web-secsdk-uid=", StringComparison.OrdinalIgnoreCase)
                                      || cookie.Contains("__security_mc_1_s_sdk_crypt_sdk=", StringComparison.OrdinalIgnoreCase)
                                      || cookie.Contains("bd_ticket_guard_client_data=", StringComparison.OrdinalIgnoreCase);
        return hasLoginSession || hasVisitorSecurityState;
    }

    public bool IsAutoParseEnabled(PluginConfig config) => config.AutoParseDouyinLinks;

    public bool IsPluginResultMessage(string text)
    {
        return text.StartsWith("Douyin 解析", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("📺 播放地址: https://live.douyin.com/", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("📺 播放地址: https://webcast.amemv.com/", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("抖音解析", StringComparison.OrdinalIgnoreCase);
    }

}
