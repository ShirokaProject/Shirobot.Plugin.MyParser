using MyParser.Provider.Heybox.Parsing;
using Shirobot.Plugin.MyParser.MessageHandling;

namespace MyParser.Provider.Heybox;

[MyParserProvider("heybox")]
public sealed class HeyboxProviderModule : MyParserProviderModuleBase, ICookieValidator, IProviderCookieStore, IProviderAutoParsePolicy, IProviderAvailabilityPolicy, IProviderResultMessageClassifier, IProviderMediaCardRendererFactory, IProviderMediaPresentation
{
    public override string Id => "heybox";

    public override string DisplayName => "小黑盒";

    public IProviderMediaCardRenderer CreateMediaCardRenderer(ProviderCardRenderContext context) => new HeyboxMediaCardRenderer(context);

    MediaPresentation IProviderMediaPresentation.Describe(ParsedMedia media, PluginConfig config)
    {
        if (media.Kind == ParsedMediaKind.Gallery)
            return new() { FullPostCard = true, Gallery = GalleryPresentation.FromMedia(media, config, DisplayName) };

        return media.Kind == ParsedMediaKind.Other && media.Content.Any(block => !string.IsNullOrWhiteSpace(block.Text))
            ? new() { FullPostCard = true }
            : MediaPresentation.Default;
    }

    public IReadOnlyList<ProviderCookieDescriptor> CookieDescriptors =>
    [
        new(
            Id,
            DisplayName,
            "heybox.txt",
            cookie => MyParserRuntime.HeyboxCookie = cookie,
            LooksLikeCookie,
            EmptyHint: "可在插件的 Cookie 管理页面填写小黑盒 Cookie，保存后自动重载；未配置 Cookie 时会以游客态解析。",
            InvalidHint: "请确保配置内容是小黑盒网页或接口请求头 Cookie: 后面的完整值。")
    ];

    public override IReadOnlyList<IParseProvider> CreateProviders(PluginConfig config)
    {
        return [new HeyboxParseProvider(new HeyboxParser(config))];
    }

    public bool IsAutoParseEnabled(PluginConfig config) => config.EnableHeybox && config.AutoParseHeyboxLinks;

    public bool IsProviderEnabled(PluginConfig config) => config.EnableHeybox;

    public bool LooksLikeCookie(string cookie) => HeyboxParser.LooksLikeCookie(cookie);

    public bool IsPluginResultMessage(string text)
    {
        return text.StartsWith("小黑盒解析", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("Heybox 解析", StringComparison.OrdinalIgnoreCase);
    }
}
