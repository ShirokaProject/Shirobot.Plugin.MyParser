using System.Text.RegularExpressions;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.X.Parsing;

public static partial class XUrlExtractor
{
    [GeneratedRegex(@"status/(\d{1,25})(?:/[^/\s<>""']*)?", RegexOptions.IgnoreCase)]
    private static partial Regex StatusRegex();

    public static bool IsSupportedHost(string host) => ShareLinkDomains.IsSiteHost(SharePlatform.X, host ?? string.Empty);

    public static bool TryExtractStatusId(string text, out string statusId)
    {
        statusId = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            if (!IsSupportedHost(uri.IdnHost))
            {
                continue;
            }

            var matchStatus = StatusRegex().Match(uri.AbsolutePath);
            if (!matchStatus.Success)
            {
                continue;
            }

            statusId = matchStatus.Groups[1].Value;
            return true;
        }

        return false;
    }
}
