using System.Text.RegularExpressions;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.Douyin.Parsing;

internal readonly record struct DouyinLiveLink(string Id, bool IsWebRoom);

internal static partial class DouyinUrlParser
{
    public static bool ContainsDouyinUrl(string text) => ExtractDouyinUrl(text) is not null;

    public static string? ExtractBareAwemeId(string text) =>
        BareAwemeIdRegex().IsMatch(text.Trim()) ? text.Trim() : null;

    public static string? ExtractDouyinUrl(string text)
    {
        return DouyinUrlMatcher.ExtractDouyinUrl(text);
    }

    // 直播网页用固定房间号，移动端分享链接用本场直播 ID。
    public static DouyinLiveLink? ExtractLiveLink(Uri uri)
    {
        if (!ShareLinkDomains.IsSiteHost(SharePlatform.Douyin, uri.IdnHost)) return null;
        var path = uri.AbsolutePath;
        var liveHost = uri.IdnHost.Equals("live.douyin.com", StringComparison.OrdinalIgnoreCase);
        if (LiveSharePathRegex().Match(path) is { Success: true } share)
            return new(share.Groups[1].Value, false);
        if (liveHost && IsRoomNumber(path.Trim('/'))) return new(path.Trim('/'), true);
        if (LiveWebPathRegex().Match(path) is { Success: true } web)
            return new(web.Groups[1].Value, true);
        if (!liveHost && !uri.IdnHost.Equals("webcast.amemv.com", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("/webcast/", StringComparison.OrdinalIgnoreCase) && path is not ("/" or "/live" or "/live/"))
            return null;

        var webRid = GetQueryValue(uri.Query, "web_rid") ?? GetQueryValue(uri.Query, "webRid");
        if (IsRoomNumber(webRid)) return new(webRid!, true);
        var roomId = GetQueryValue(uri.Query, "room_id") ?? GetQueryValue(uri.Query, "room_id_str");
        return IsRoomNumber(roomId) ? new(roomId!, false) : null;
    }

    internal static bool IsRoomNumber(string? id) => id is { Length: > 0 and <= 25 } && id.All(char.IsAsciiDigit);

    public static string? ExtractAwemeId(string input)
    {
        if (Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri))
        {
            if (uri.Scheme is not ("http" or "https") || !ShareLinkDomains.IsSiteHost(SharePlatform.Douyin, uri.IdnHost)) return null;

            foreach (var pattern in AwemeIdPatterns())
            {
                var match = Regex.Match(uri.AbsolutePath, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (match.Success && match.Groups[1].Value.Length >= 15) return match.Groups[1].Value;
            }

            foreach (var key in new[] { "modal_id", "aweme_id", "itemId", "note_id" })
            {
                var value = GetQueryValue(uri.Query, key);
                if (value is not null && Regex.IsMatch(value, @"^\d{15,25}$")) return value;
            }

            return null;
        }

        foreach (var pattern in AwemeIdPatterns())
        {
            var match = Regex.Match(input, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (match.Success && match.Groups[1].Value.Length >= 15)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    private static string? GetQueryValue(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (string.Equals(Uri.UnescapeDataString(pair[0]), key, StringComparison.OrdinalIgnoreCase))
                return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : null;
        }

        return null;
    }

    public static Uri MakeAbsolute(Uri location, Uri baseUri) => location.IsAbsoluteUri ? location : new Uri(baseUri, location);

    public static IEnumerable<string> GetSharePageUrls(string awemeId, string originalUrl)
    {
        var videoShareUrl = $"https://www.iesdouyin.com/share/video/{awemeId}/";
        var noteShareUrl = $"https://www.iesdouyin.com/share/note/{awemeId}/";
        var slidesShareUrl = $"https://www.iesdouyin.com/share/slides/{awemeId}/";
        var path = new Uri(originalUrl).AbsolutePath;
        var isGallery = path.Contains("/note/", StringComparison.OrdinalIgnoreCase)
                        || path.Contains("/slides/", StringComparison.OrdinalIgnoreCase);
        return (isGallery
                ? new[] { slidesShareUrl, noteShareUrl, videoShareUrl, originalUrl }
                : new[] { videoShareUrl, slidesShareUrl, noteShareUrl, originalUrl })
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string[] AwemeIdPatterns() =>
    [
        @"/video/(\d{15,25})",
        @"/note/(\d{15,25})",
        @"/aweme/detail/(\d{15,25})",
        @"/share/video/(\d{15,25})",
        @"/share/slides/(\d{15,25})(?:/|$)",
        @"modal_id=(\d{15,25})",
        "aweme_id[=\\\"':]+(\\d{15,25})",
        "itemId[\\\"':]+(\\d{15,25})",
        "note_id[=\\\"':]+(\\d{15,25})",
    ];

    [GeneratedRegex(@"^[1-9][0-9]{14,24}$")]
    private static partial Regex BareAwemeIdRegex();

    [GeneratedRegex(@"^/(?:douyin/)?webcast/(?:reflow|room)/([0-9]{1,25})(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex LiveSharePathRegex();

    [GeneratedRegex(@"^/(?:root/)?live/([0-9]{1,25})/?$", RegexOptions.IgnoreCase)]
    private static partial Regex LiveWebPathRegex();
}
