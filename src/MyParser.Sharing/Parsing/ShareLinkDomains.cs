using System.Text.RegularExpressions;

namespace Shirobot.Plugin.MyParser.Parsing;

internal enum SharePlatform { Bilibili, Douyin, Heybox, NetEase, Weixin, YouTube, X }

internal static partial class ShareLinkDomains
{
    private static readonly (SharePlatform Platform, string[] Sites, string[] ShortLinks)[] Domains =
    [
        (SharePlatform.Bilibili, ["bilibili.com"], ["b23.tv", "bili2233.cn"]),
        (SharePlatform.Douyin, ["douyin.com", "iesdouyin.com", "webcast.amemv.com"], ["v.douyin.com"]),
        (SharePlatform.Heybox, ["xiaoheihe.cn", "heybox.cn", "maxjia.com"], []),
        (SharePlatform.NetEase, ["music.163.com"], ["163cn.tv"]),
        (SharePlatform.Weixin, ["weixin.qq.com"], []),
        (SharePlatform.YouTube, ["youtube.com"], ["youtu.be"]),
        (SharePlatform.X, ["x.com", "twitter.com", "fxtwitter.com", "vxtwitter.com", "fixupx.com"], ["t.co"]),
    ];

    public static bool IsShortHost(SharePlatform platform, string host) =>
        ClassifyHost(host) == (platform, true);

    public static bool IsSiteHost(SharePlatform platform, string host) =>
        ClassifyHost(host) == (platform, false);

    public static bool IsPlatformHost(SharePlatform platform, string host) =>
        FindPlatform(host) == platform;

    public static SharePlatform? FindPlatform(string host) => ClassifyHost(host)?.Platform;

    private static (SharePlatform Platform, bool IsShort)? ClassifyHost(string host)
    {
        foreach (var (platform, _, shortLinks) in Domains)
            if (shortLinks.Contains(host, StringComparer.OrdinalIgnoreCase)) return (platform, true);
        foreach (var (platform, sites, _) in Domains)
        {
            foreach (var site in sites)
            {
                if (host.Equals(site, StringComparison.OrdinalIgnoreCase)
                    || (host.Length > site.Length && host[host.Length - site.Length - 1] == '.'
                        && host.EndsWith(site, StringComparison.OrdinalIgnoreCase)))
                    return (platform, false);
            }
        }
        return null;
    }

    public static bool IsSupportedUri(Uri uri) =>
        FindPlatform(uri.IdnHost) is not null
        && (uri.AbsolutePath.Length > 1 || uri.Query.Length > 0 || uri.Fragment.StartsWith("#/", StringComparison.Ordinal));

    public static string? ExtractSupportedLink(string? text) =>
        EnumerateLinks(text).FirstOrDefault(IsSupportedUri)?.AbsoluteUri;

    public static IEnumerable<Uri> EnumerateLinks(string? text) =>
        EnumerateCandidates(text?.Replace("\\/", "/", StringComparison.Ordinal)).Select(link => link.Uri);

    public static IEnumerable<(int Index, string Text, Uri Uri)> EnumerateCandidates(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        foreach (Match match in LinkRegex().Matches(text))
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', '!', '?', '，', '。', '；', '！', '？', '、', ')', '）', ']', '】', '》', '”', '’', '}');
            var url = candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                      || candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? candidate
                : "https://" + candidate;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.IsDefaultPort)
                yield return (match.Index, candidate, uri);
        }
    }

    [GeneratedRegex("""https?://[^\s<>"'，。]+|(?<![\w./@:-])(?:[\p{L}0-9-]+\.)+[\p{L}0-9-]+/[^\s<>"'，。]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkRegex();
}
