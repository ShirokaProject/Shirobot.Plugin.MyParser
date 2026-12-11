using ShiroBot.SDK.Models;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using MyParser.Provider.BiliBili.Services;
using MyParser.Provider.BiliBili.Parsing;
using MyParser.Provider.BiliBili.Infrastructure;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.MessageHandling;

namespace MyParser.Provider.BiliBili;

[MyParserProvider("bilibili")]
public sealed class BilibiliProviderModule : MyParserProviderModuleBase, IProviderTextNormalizer, IIncomingProviderTextNormalizer, ICookieValidator, IProviderCookieStore, IProviderAutoParsePolicy, IProviderResultMessageClassifier, IProviderReplyParseTextBuilder, IProviderMediaCardRendererFactory, IProviderMediaPresentation
{
    public override string Id => "bilibili";

    public override string DisplayName => "Bilibili";

    public IProviderMediaCardRenderer CreateMediaCardRenderer(ProviderCardRenderContext context) => new BilibiliMediaCardRenderer(context);

    MediaPresentation IProviderMediaPresentation.Describe(ParsedMedia media, PluginConfig config) =>
        new()
        {
            PreviewOnly = media.Attributes.GetValueOrDefault("preview_only") == "true",
            CoverMode = media.ProviderId == "bilibili-article" ? CoverMode.RenderWithoutImage : CoverMode.Default,
            CoverCaption = media.ProviderId == "bilibili-live" && media.Kind == ParsedMediaKind.Live
                ? $"📺 播放地址: https://live.bilibili.com/blackboard/activity-player-v3.html?cid={Uri.EscapeDataString(media.MediaId)}&danmaku=0&entrance=0&recommend=0"
                : null,
            OriginalImages = media.ProviderId == "bilibili-article" && media.Attributes.GetValueOrDefault("is_dynamic") == "true"
                ? new OriginalImagesPresentation("哔哩哔哩动态", MediaCardPlatform.Bilibili)
                : null,
            SuppressCollectionLinks = media.ProviderId is "bilibili" or "bilibili-bangumi",
            Selection = DescribeSelection(media, config),
            LiveReplayRank = media.Kind == ParsedMediaKind.Live && config.IsBilibiliLiveReplayEnabled()
                ? stream => GetLiveStreamRank(stream, config.BilibiliBlockPcdn)
                : null,
        };

    void IProviderMediaPresentation.DisposePresentation(string providerId)
    {
        if (providerId is "bilibili" or "bilibili-bangumi")
            BilibiliMultiPageReplyCache.Clear();
    }

    private static SelectionPresentation? DescribeSelection(ParsedMedia media, PluginConfig config)
    {
        if (media.ProviderId is not ("bilibili" or "bilibili-bangumi"))
            return null;

        var isBangumi = media.ProviderId == "bilibili-bangumi";
        var hasPageCount = int.TryParse(media.Attributes.GetValueOrDefault("pages"), out var pages);
        var pageCount = hasPageCount ? Math.Max(1, pages) : Math.Max(1, media.Kind == ParsedMediaKind.Collection ? media.Assets.Count : 1);
        string? fallback = null;
        if (media.Kind is ParsedMediaKind.Video or ParsedMediaKind.Collection && (config.IsCoverEnabled(media.ProviderId) || pageCount > 1))
        {
            var currentPage = int.TryParse(media.Attributes.GetValueOrDefault("requested_page"), out var page)
                ? Math.Clamp(page, 1, pageCount) : 1;
            fallback = $"{media.Title}\n{media.SourceUrl}";
            if (isBangumi)
                fallback += $"\n当前解析 第{currentPage}/{pageCount}集，10分钟内回复数字解析并发送剧集。";
            else if (pageCount > 1)
                fallback += $"\n当前解析 P{currentPage}/{pageCount}，当前多P，用数字或 p 加数字回复本消息解析并发送对应 P。";
        }

        return new SelectionPresentation(fallback, hasPageCount, (source, messageId, messages, replyHandler) =>
        {
            if (isBangumi)
            {
                var urls = Enumerable.Range(1, pageCount)
                    .Select(index => media.Attributes.GetValueOrDefault($"episode_url_{index}", string.Empty)).ToArray();
                BilibiliMultiPageReplyCache.RegisterSelections(source, messageId, urls, messages, replyHandler);
            }
            else
                BilibiliMultiPageReplyCache.Register(source, messageId, media.MediaId, pageCount, messages, replyHandler);
        });
    }

    private static int GetLiveStreamRank(ProviderLiveReplayStream stream, bool blockPcdn) =>
        (blockPcdn && BilibiliCdnPolicy.IsPcdnUrl(stream.Url) ? 1000 : 0)
        + ((stream.Protocol, stream.Format, stream.Codec) switch
        {
            ("http_hls", "fmp4", "avc") => 0,
            ("http_hls", "ts", "avc") => 1,
            ("http_stream", "flv", "avc") => 2,
            ("http_hls", "fmp4", "hevc") => 3,
            ("http_hls", "ts", "hevc") => 4,
            ("http_stream", "flv", "hevc") => 5,
            ("http_hls", "fmp4", "av1") => 6,
            _ => 99,
        });

    public IReadOnlyList<ProviderCookieDescriptor> CookieDescriptors =>
    [
        new(
            Id,
            DisplayName,
            "bilibili.txt",
            cookie => MyParserRuntime.BilibiliCookie = cookie,
            LooksLikeCookie,
            EmptyHint: "请在插件的 Cookie 管理页面填写哔哩哔哩 Cookie，保存后自动重载。",
            InvalidHint: "请确保配置内容包含 SESSDATA/bili_jct 等 Cookie。")
    ];

    public override IReadOnlyList<IParseProvider> CreateProviders(PluginConfig config)
    {
        var parser = new BilibiliParser(config);
        return
        [
            new BilibiliArticleParseProvider(parser),
            new BilibiliBangumiParseProvider(new BilibiliBangumiParser(parser.HttpClient, config), parser),
            new BilibiliLiveParseProvider(new BilibiliLiveParser(parser.HttpClient, config)),
            new BilibiliParseProvider(parser),
        ];
    }

    public string? NormalizeParseText(string text)
    {
        return BilibiliUrlParser.ExtractStrictBilibiliUrl(text)
               ?? BilibiliUrlParser.NormalizeStandaloneBilibiliId(text);
    }

    public string? NormalizeParseText(IncomingMessage message)
    {
        var text = message.GetPlainText();
        return BilibiliUrlParser.ExtractStrictBilibiliUrl(text)
               ?? BilibiliUrlParser.NormalizeStandaloneBvid(text)
               ?? BilibiliUrlParser.NormalizeStandaloneBangumiId(text)
               ?? (BilibiliLightAppUrlExtractor.ExtractParseText(message) is { } extracted
                   ? BilibiliUrlParser.ExtractStrictBilibiliUrl(extracted)
                   : null);
    }

    public bool LooksLikeCookie(string cookie) => BilibiliParser.LooksLikeBilibiliCookie(cookie);

    public bool IsAutoParseEnabled(PluginConfig config) => config.AutoParseBilibiliLinks;

    public bool IsPluginResultMessage(string text)
    {
        return text.StartsWith("Bilibili 视频解析", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("Bilibili 直播解析", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("Bilibili 图文解析", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("Bilibili 专栏解析", StringComparison.OrdinalIgnoreCase);
    }

    public string? TryBuildParseText(IncomingMessage message)
    {
        var text = message.GetPlainText().Trim();
        if (!BilibiliMultiPageReplyCache.TryParsePage(text, out var page))
        {
            return null;
        }

        var reply = message.GetQqReply();
        var quotedMessageId = message.GetQuote()?.MessageId ?? reply?.MessageId;
        if (!string.IsNullOrWhiteSpace(quotedMessageId))
        {
            var selection = BilibiliMultiPageReplyCache.Resolve(message, quotedMessageId, page, allowSubscribed: false);
            if (selection is not null) return selection;
        }
        if (reply is null)
        {
            return null;
        }

        var repliedText = reply.GetPlainText().Trim();
        return IsDeferredParseText(repliedText) ? repliedText + page : null;
    }

    public bool IsDeferredParseText(string text)
    {
        return System.Text.RegularExpressions.Regex.IsMatch(
            text.Trim(),
            @"^https?://www\.bilibili\.com/video/BV[0-9A-Za-z]{10}/?\?p=\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

}
