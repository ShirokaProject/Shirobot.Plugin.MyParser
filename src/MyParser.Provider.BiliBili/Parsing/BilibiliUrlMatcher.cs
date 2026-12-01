using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.BiliBili.Parsing;

internal static class BilibiliUrlMatcher
{
    public static bool ContainsStrictBilibiliUrl(string text) => ExtractStrictBilibiliUrl(text) is not null;

    public static string? ExtractStrictBilibiliUrl(string text) =>
        ShareLinkDomains.EnumerateLinks(text).FirstOrDefault(uri => uri.AbsolutePath.Length > 1
            && ShareLinkDomains.IsPlatformHost(SharePlatform.Bilibili, uri.IdnHost))?.AbsoluteUri;

    public static string? ExtractShortUrl(string text) =>
        ShareLinkDomains.EnumerateLinks(text).FirstOrDefault(uri => uri.AbsolutePath.Length > 1
            && ShareLinkDomains.IsShortHost(SharePlatform.Bilibili, uri.IdnHost))?.AbsoluteUri;

    public static IEnumerable<string> ExtractHttpUrls(string text) =>
        ShareLinkDomains.EnumerateLinks(text).Select(uri => uri.AbsoluteUri);
}
