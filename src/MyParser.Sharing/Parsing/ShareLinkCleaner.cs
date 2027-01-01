using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Shirobot.Plugin.MyParser.Parsing;

internal static partial class ShareLinkCleaner
{
    private static readonly HashSet<string> CommonTracking = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid", "gclid", "dclid", "gclsrc", "msclkid", "ttclid", "twclid", "yclid",
        "gbraid", "wbraid", "srsltid", "mc_eid", "mc_cid", "_ga", "_gl",
    };

    private static readonly Dictionary<SharePlatform, HashSet<string>> PlatformTracking = new()
    {
        [SharePlatform.Bilibili] = new(StringComparer.OrdinalIgnoreCase)
        {
            "spm", "spmid", "spm_id_from", "from_spm_id", "from_spmid", "from_source", "refer_from",
            "vd_source", "trackid", "track_id", "buvid", "up_id", "seid", "plat_id", "unique_k", "timestamp",
            "share_from", "share_source", "share_medium", "share_plat", "share_session_id", "share_tag",
            "share_id", "share_times", "share_origin", "is_story_h5", "live_from", "msource", "csource",
        },
        [SharePlatform.Douyin] = new(StringComparer.OrdinalIgnoreCase)
        {
            "extra_params", "previous_page", "enter_from", "share_from", "share_source", "share_app_id", "share_link_id",
            "share_iid", "share_token", "share_scene", "share_sign", "u_code", "sec_uid", "timestamp", "_t", "_r",
        },
        [SharePlatform.Weixin] = new(StringComparer.OrdinalIgnoreCase)
            { "mpshare", "scene", "srcid", "devicetype", "nettype", "launchid", "from" },
        [SharePlatform.YouTube] = new(StringComparer.OrdinalIgnoreCase) { "si", "feature", "pp" },
        [SharePlatform.X] = new(StringComparer.OrdinalIgnoreCase) { "s", "t", "cn", "ref_src", "ref_url" },
        [SharePlatform.Heybox] = new(StringComparer.OrdinalIgnoreCase) { "h_camp", "h_session_id", "h_src" },
        [SharePlatform.NetEase] = new(StringComparer.OrdinalIgnoreCase) { "uct2", "dlt", "app_version" },
    };

    internal static async Task<string?> CleanTextAsync(string text, PluginConfig config, CancellationToken cancellationToken)
    {
        var output = new StringBuilder(text.Length);
        var copied = 0;
        foreach (var (index, raw, parsed) in ShareLinkDomains.EnumerateCandidates(text))
        {
            var uri = raw.Contains("&amp;", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(WebUtility.HtmlDecode(parsed.OriginalString), UriKind.Absolute, out var decoded)
                ? decoded : parsed;
            if (ShareLinkDomains.FindPlatform(uri.IdnHost) is not { } platform || !ShareLinkDomains.IsSupportedUri(uri)) continue;
            if (!config.IsPlatformEnabled(platform)) return null;
            var clean = await CleanAsync(uri, platform, config, cancellationToken).ConfigureAwait(false);
            if (clean is null) return null;
            output.Append(text, copied, index - copied).Append(clean);
            copied = index + raw.Length;
        }
        return copied == 0 ? null : output.Append(text, copied, text.Length - copied).ToString();
    }

    private static async Task<string?> CleanAsync(Uri uri, SharePlatform platform, PluginConfig config,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SafeHttpTransport.IsAllowedUri(uri)) return null;

        if (ShareLinkDomains.IsShortHost(platform, uri.IdnHost))
        {
            // youtu.be already carries the video ID; the cleaned short URL needs no network request.
            if (platform == SharePlatform.YouTube) return RemoveTracking(uri, platform);

            var resolved = await UrlRedirectResolver.ResolveLinkAsync(uri, platform, config, cancellationToken,
                requireFinal: true).ConfigureAwait(false);
            if (!Uri.TryCreate(resolved, UriKind.Absolute, out var landing)
                || !ShareLinkDomains.IsSiteHost(platform, landing.IdnHost)) return null;
            uri = landing;
        }

        return RemoveTracking(uri, platform);
    }

    private static string RemoveTracking(Uri uri, SharePlatform platform)
    {
        var url = uri.OriginalString;
        var douyinWork = platform == SharePlatform.Douyin && DouyinWorkPath().IsMatch(uri.AbsolutePath);
        var biliVideo = platform == SharePlatform.Bilibili && BilibiliVideoPath().IsMatch(uri.AbsolutePath);
        var fragmentIndex = url.IndexOf('#');
        if (fragmentIndex < 0) return FilterQuery(url, platform, douyinWork, biliVideo);

        var fragment = url[fragmentIndex..];
        // NetEase and other hash routers put the actual route and query after '#'.
        if (fragment.StartsWith("#/", StringComparison.Ordinal) || fragment.StartsWith("#!/", StringComparison.Ordinal))
            fragment = FilterQuery(fragment, platform);
        return FilterQuery(url[..fragmentIndex], platform, douyinWork, biliVideo) + fragment;
    }

    private static string FilterQuery(string url, SharePlatform platform,
        bool douyinWork = false, bool biliVideo = false)
    {
        var queryIndex = url.IndexOf('?');
        if (queryIndex < 0) return url;
        var parts = url[(queryIndex + 1)..].Split('&');
        var keys = parts.Select(part => Uri.UnescapeDataString(part.Split('=', 2)[0])).ToArray();
        if (keys.Any(key => key.Equals("X-Amz-Signature", StringComparison.OrdinalIgnoreCase)
                         || key.Equals("X-Goog-Signature", StringComparison.OrdinalIgnoreCase))
            || keys.Contains("sig", StringComparer.OrdinalIgnoreCase) && keys.Contains("sv", StringComparer.OrdinalIgnoreCase))
            return url;

        // A Douyin work path already carries its ID. Keep only explicit playback or gallery options.
        var kept = parts.Where((_, index) => douyinWork
            ? keys[index].Equals("t", StringComparison.OrdinalIgnoreCase) || keys[index].Equals("is_slides", StringComparison.OrdinalIgnoreCase)
            : !(biliVideo && keys[index].Equals("mid", StringComparison.OrdinalIgnoreCase))
                && !IsTracking(keys[index], platform)).ToArray();
        if (kept.Length == parts.Length) return url;
        var query = string.Join('&', kept);
        return query.Length == 0 ? url[..queryIndex] : url[..queryIndex] + "?" + query;
    }

    private static bool IsTracking(string key, SharePlatform platform) =>
        key.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) || CommonTracking.Contains(key)
        || (PlatformTracking.TryGetValue(platform, out var rules) && rules.Contains(key));

    [GeneratedRegex(@"^/(?:share/)?(?:video|note|slides|music|article|aweme/detail)/[1-9][0-9]{14,24}/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DouyinWorkPath();

    [GeneratedRegex(@"^/(?:zh-Hans/|zh-Hant/)?video/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BilibiliVideoPath();
}
