using System.Text.RegularExpressions;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.NetEaseCloudMusic.Parsing;

internal static partial class NetEaseUrlMatcher
{
    public static bool ContainsNetEaseSongUrl(string text)
    {
        return ExtractSongIdFromUrl(text) is not null || ExtractShortUrl(text) is not null;
    }

    public static long? ExtractSongIdFromUrl(string text)
    {
        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            if (!IsSongRoute(uri)) continue;
            var id = GetSongQueryValue(uri);
            if (long.TryParse(id, out var songId) && songId > 0) return songId;
        }

        return null;
    }

    public static long? ExtractAlbumIdFromUrl(string text)
    {
        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            if (!ShareLinkDomains.IsSiteHost(SharePlatform.NetEase, uri.IdnHost)) continue;
            var path = uri.AbsolutePath.TrimEnd('/');
            var query = uri.Query;
            if (uri.Fragment.StartsWith("#/", StringComparison.Ordinal))
            {
                var route = uri.Fragment[1..].Split('?', 2);
                path = route[0].TrimEnd('/');
                query = route.Length == 2 ? "?" + route[1] : string.Empty;
            }
            if (path is not ("/album" or "/m/album")) continue;
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Split('=', 2);
                if (pair.Length == 2
                    && string.Equals(Uri.UnescapeDataString(pair[0]), "id", StringComparison.OrdinalIgnoreCase)
                    && long.TryParse(Uri.UnescapeDataString(pair[1]), out var id) && id > 0)
                    return id;
            }
        }
        return null;
    }

    public static string? ExtractSongUrl(string text)
    {
        var id = ExtractSongIdFromUrl(text);
        if (id is not null)
        {
            return NetEaseUrlParser.BuildSongUrl(id.Value);
        }

        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            if (IsSongRoute(uri)) return uri.AbsoluteUri;
        }

        return null;
    }

    public static string? ExtractShortUrl(string text)
    {
        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            if (!ShareLinkDomains.IsShortHost(SharePlatform.NetEase, uri.IdnHost)) continue;
            var token = uri.AbsolutePath.Trim('/');
            if (ShortCodeRegex().IsMatch(token)) return uri.ToString();
        }

        return null;
    }

    private static bool IsSongRoute(Uri uri)
    {
        if (!ShareLinkDomains.IsSiteHost(SharePlatform.NetEase, uri.IdnHost)) return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        return path is "/song" or "/m/song"
               || uri.Fragment.StartsWith("#/song", StringComparison.OrdinalIgnoreCase)
               || uri.Fragment.StartsWith("#/m/song", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetSongQueryValue(Uri uri)
    {
        var query = uri.Query;
        if (string.IsNullOrEmpty(query) && uri.Fragment.Contains('?', StringComparison.Ordinal))
            query = uri.Fragment[(uri.Fragment.IndexOf('?') + 1)..];

        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (string.Equals(Uri.UnescapeDataString(pair[0]), "id", StringComparison.OrdinalIgnoreCase))
                return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : null;
        }

        return null;
    }

    [GeneratedRegex(@"^[0-9A-Za-z]+$")]
    private static partial Regex ShortCodeRegex();
}
