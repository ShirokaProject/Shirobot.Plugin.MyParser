using System.Text.RegularExpressions;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.WeixinChannels.Parsing;

internal static partial class WeixinChannelsUrlMatcher
{
    public static bool ContainsWeixinChannelsUrl(string text) => TryExtractShareUrl(text, out _);

    public static bool TryExtractShareUrl(string text, out string shareUrl)
    {
        shareUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            if (!ShareLinkDomains.IsSiteHost(SharePlatform.Weixin, uri.IdnHost)
                || !SphPathRegex().IsMatch(uri.AbsolutePath))
            {
                continue;
            }

            shareUrl = uri.ToString();
            return true;
        }

        return false;
    }

    [GeneratedRegex(@"^/sph/[A-Za-z0-9_-]+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SphPathRegex();
}
