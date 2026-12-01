using System.Text.RegularExpressions;

namespace Shirobot.Plugin.MyParser.Parsing;

internal enum SharePlatform { Bilibili, Douyin, Heybox, NetEase, Weixin, YouTube, X }

internal static partial class ShareLinkDomains
{
    public const string DefaultBilibili = "b23.tv, bili2233.cn";
    public const string DefaultDouyin = "v.douyin.com";
    public const string DefaultNetEase = "163cn.tv";
    public const string DefaultYouTube = "youtu.be";
    public const string DefaultX = "t.co";
    public const string BilibiliSites = "bilibili.com";
    public const string DouyinSites = "douyin.com, iesdouyin.com, webcast.amemv.com";
    public const string HeyboxSites = "xiaoheihe.cn, heybox.cn, maxjia.com";
    public const string NetEaseSites = "music.163.com";
    public const string WeixinSites = "weixin.qq.com";
    public const string YouTubeSites = "youtube.com";
    public const string XSites = "x.com, twitter.com, fxtwitter.com, vxtwitter.com, fixupx.com";

    private sealed record PlatformDomains(HashSet<string> Sites, HashSet<string> ShortLinks);

    private static readonly PlatformDomains[] Defaults = Build(new PluginConfig());
    private static PlatformDomains[] _domains = Defaults;

    private static PlatformDomains[] Build(PluginConfig config) =>
    [
        Create(config.BilibiliLinkDomains, config.BilibiliShortLinkDomains),
        Create(config.DouyinLinkDomains, config.DouyinShortLinkDomains),
        Create(config.HeyboxLinkDomains, config.HeyboxShortLinkDomains),
        Create(config.NetEaseLinkDomains, config.NetEaseShortLinkDomains),
        Create(config.WeixinLinkDomains, config.WeixinShortLinkDomains),
        Create(config.YouTubeLinkDomains, config.YouTubeShortLinkDomains),
        Create(config.XLinkDomains, config.XShortLinkDomains),
    ];

    private static PlatformDomains Create(string? sites, string? shortLinks) => new(ParseHosts(sites), ParseHosts(shortLinks));

    public static void Configure(PluginConfig config) => Volatile.Write(ref _domains, Build(config));
    public static void Reset() => Volatile.Write(ref _domains, Defaults);

    public static bool IsShortHost(SharePlatform platform, string host) =>
        IsShortHost(Volatile.Read(ref _domains), (int)platform, host);

    private static bool IsShortHost(PlatformDomains[] domains, int platform, string host) =>
        domains[platform].ShortLinks.Contains(host) && FindPlatform(domains, host) == (SharePlatform)platform;

    public static bool IsSiteHost(SharePlatform platform, string host)
    {
        var domains = Volatile.Read(ref _domains);
        return MatchesSite(domains, (int)platform, host) && FindPlatform(domains, host) == platform;
    }

    private static bool MatchesSite(PlatformDomains[] domains, int platform, string host) =>
        !Defaults[platform].ShortLinks.Contains(host)
        && !domains[platform].ShortLinks.Contains(host)
        && domains[platform].Sites.Any(domain =>
            host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    public static bool IsPlatformHost(SharePlatform platform, string host) =>
        FindPlatform(host) == platform;

    public static bool IsBuiltInHost(SharePlatform platform, string host) =>
        FindPlatform(Defaults, host) == platform;

    public static SharePlatform? FindPlatform(string host) => FindPlatform(Volatile.Read(ref _domains), host);

    private static SharePlatform? FindPlatform(PlatformDomains[] domains, string host)
    {
        // A configurable alias cannot override an official site of another platform.
        for (var i = 0; i < domains.Length; i++)
            if (MatchesSite(domains, i, host)) return (SharePlatform)i;
        for (var i = 0; i < domains.Length; i++)
            if (domains[i].ShortLinks.Contains(host)) return (SharePlatform)i;
        return null;
    }

    public static string? ExtractConfiguredLink(string text) =>
        EnumerateLinks(text).FirstOrDefault(uri => uri.AbsolutePath.Length > 1
            && FindPlatform(uri.IdnHost) is not null)?.AbsoluteUri;

    public static IEnumerable<Uri> EnumerateLinks(string? text) =>
        EnumerateCandidates(text?.Replace("\\/", "/", StringComparison.Ordinal)).Select(link => link.Uri);

    public static IEnumerable<(int Index, string Text, Uri Uri)> EnumerateCandidates(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        foreach (Match match in LinkRegex().Matches(text))
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', '!', '?', '，', '。', '；', '！', '？', '、', ')', '）', ']', '】', '》', '}');
            var url = candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                      || candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? candidate
                : "https://" + candidate;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.IsDefaultPort)
                yield return (match.Index, candidate, uri);
        }
    }

    private static HashSet<string> ParseHosts(string? value)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(value)) return hosts;
        foreach (var host in value.Split([',', '，', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (host.Contains('.') && Uri.CheckHostName(host) == UriHostNameType.Dns
                && Uri.TryCreate("https://" + host, UriKind.Absolute, out var uri))
                hosts.Add(uri.IdnHost);
        return hosts;
    }

    [GeneratedRegex("""https?://[^\s<>"'，。]+|(?<![\w./@:-])(?:[\p{L}0-9-]+\.)+[\p{L}0-9-]+/[^\s<>"'，。]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkRegex();
}
