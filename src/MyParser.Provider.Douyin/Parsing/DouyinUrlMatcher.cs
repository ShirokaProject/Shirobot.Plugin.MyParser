using System.Text.RegularExpressions;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.Douyin.Parsing;

internal static partial class DouyinUrlMatcher
{
    public static bool ContainsDouyinUrl(string text) => ExtractDouyinUrl(text) is not null;

    public static string? ExtractMusicId(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https")
            || !ShareLinkDomains.IsSiteHost(SharePlatform.Douyin, uri.IdnHost)) return null;
        var match = MusicPathRegex().Match(uri.AbsolutePath);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static string? ExtractDouyinUrl(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            if (IsSupportedDouyinUrl(uri))
            {
                return uri.ToString();
            }
        }

        return null;
    }

    private static bool IsSupportedDouyinUrl(Uri uri)
    {
        var host = uri.Host;
        var path = uri.AbsolutePath;
        if (ShareLinkDomains.IsShortHost(SharePlatform.Douyin, uri.IdnHost))
            return path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length == 1;
        if (!ShareLinkDomains.IsSiteHost(SharePlatform.Douyin, uri.IdnHost)) return false;

        if (string.Equals(host, "live.douyin.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "webcast.amemv.com", StringComparison.OrdinalIgnoreCase))
            return true;

        return ExtractMusicId(uri) is not null
               || VideoPathRegex().IsMatch(path)
               || NotePathRegex().IsMatch(path)
               || AwemeDetailPathRegex().IsMatch(path)
               || ShareWorkPathRegex().IsMatch(path)
               || IsShareUrlWithWorkId(uri);
    }

    private static bool IsShareUrlWithWorkId(Uri uri)
    {
        if (!uri.AbsolutePath.StartsWith("/share", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2
                && (string.Equals(Uri.UnescapeDataString(pair[0]), "modal_id", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Uri.UnescapeDataString(pair[0]), "aweme_id", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Uri.UnescapeDataString(pair[0]), "itemId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Uri.UnescapeDataString(pair[0]), "note_id", StringComparison.OrdinalIgnoreCase))
                && WorkIdRegex().IsMatch(Uri.UnescapeDataString(pair[1])))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^/video/(\d{15,25})(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex VideoPathRegex();

    [GeneratedRegex(@"^/note/(\d{15,25})(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex NotePathRegex();

    [GeneratedRegex(@"^/aweme/detail/(\d{15,25})(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AwemeDetailPathRegex();

    [GeneratedRegex(@"^/share/(?:video|note)/(\d{15,25})(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ShareWorkPathRegex();

    [GeneratedRegex(@"^/(?:share/)?music/([0-9]{15,25})/?$", RegexOptions.IgnoreCase)]
    private static partial Regex MusicPathRegex();

    [GeneratedRegex(@"^\d{15,25}$")]
    private static partial Regex WorkIdRegex();
}
