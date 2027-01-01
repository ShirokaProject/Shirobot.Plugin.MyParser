using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Shirobot.Plugin.MyParser.Utility;

namespace Shirobot.Plugin.MyParser.Parsing;

/// <summary>Expands HTTP redirects in message text before a parser provider is selected.</summary>
public static class UrlRedirectResolver
{
    public const int MaximumRedirects = 10;

    public static CookieContainer SharedCookies { get; } = new();
    private static readonly HttpClient Client = CreateClient();

    public static async Task<string> ResolveTextAsync(string text, CancellationToken cancellationToken = default, PluginConfig? config = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;

        text = text.Replace("\\/", "/", StringComparison.Ordinal);
        var result = new StringBuilder(text.Length);
        var copied = 0;
        foreach (var (index, rawUrl, uri) in ShareLinkDomains.EnumerateCandidates(text))
        {
            if (!SafeHttpTransport.IsAllowedUri(uri)
                || ShareLinkDomains.FindPlatform(uri.IdnHost) is not { } platform
                || (config is not null && !config.IsPlatformEnabled(platform))) continue;
            if (platform == SharePlatform.X && ShareLinkDomains.IsSiteHost(platform, uri.IdnHost)) continue;
            try
            {
                var resolved = await ResolveLinkAsync(uri, platform, config, cancellationToken, requireFinal: false).ConfigureAwait(false);
                if (!string.Equals(resolved, rawUrl, StringComparison.Ordinal))
                {
                    result.Append(text, copied, index - copied).Append(resolved);
                    copied = index + rawUrl.Length;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or SocketException)
            {
                ParseTaskLog.Warning($"短链接展开失败，继续尝试解析原链接: stage=resolve_link, provider={platform}, host={uri.IdnHost}, exception={ex}");
            }
        }

        return copied == 0 ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    internal static async Task<string> ResolveLinkAsync(Uri uri, SharePlatform platform, PluginConfig? config,
        CancellationToken cancellationToken, bool requireFinal)
    {
        var proxy = HttpProxySettings.Create(config?.GetHttpProxy(platform));
        using var proxied = proxy is null ? null : CreateClient(proxy);
        return await NetworkRetry.ExecuteAsync(
            token => ResolveAsync(uri, platform, proxied ?? Client, proxy, token, requireFinal),
            config?.NetworkRetryCount ?? 0, cancellationToken, requireFinal ? null : "resolve_link").ConfigureAwait(false);
    }

    private static async Task<string> ResolveAsync(Uri uri, SharePlatform platform, HttpClient client, IWebProxy? proxy,
        CancellationToken cancellationToken, bool requireFinal)
    {
        var current = uri;
        for (var hop = 0; hop < MaximumRedirects; hop++)
        {
            if (!await SafeHttpTransport.IsPublicHttpTargetAsync(current, cancellationToken, proxy).ConfigureAwait(false))
            {
                return uri.ToString();
            }
            if (ShareLinkDomains.FindPlatform(current.IdnHost) != platform) return uri.ToString();

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (NetworkRetry.IsTransientStatus(response.StatusCode)) response.EnsureSuccessStatusCode();
            var statusCode = (int)response.StatusCode;
            if (statusCode is not (300 or 301 or 302 or 303 or 307 or 308) || response.Headers.Location is null)
            {
                if (requireFinal && (statusCode is 404 or 410 || response.Headers.Location is null && statusCode is >= 300 and < 400))
                    return uri.AbsoluteUri;
                return response.RequestMessage?.RequestUri?.ToString() ?? current.ToString();
            }

            var previous = current;
            current = response.Headers.Location.IsAbsoluteUri
                ? response.Headers.Location
                : new Uri(current, response.Headers.Location);
            if (!SafeHttpTransport.IsAllowedUri(current)
                || (requireFinal && !current.IsDefaultPort)
                || ShareLinkDomains.FindPlatform(current.IdnHost) != platform
                || (previous.Scheme == Uri.UriSchemeHttps && current.Scheme != Uri.UriSchemeHttps))
            {
                return uri.ToString();
            }
            if (platform == SharePlatform.Douyin && ShareLinkDomains.IsSiteHost(platform, current.IdnHost)
                && Regex.IsMatch(current.AbsolutePath, @"^/(?:share/)?(?:video|note|music|article|slides)/[1-9][0-9]{14,24}/?$",
                    RegexOptions.IgnoreCase))
            {
                return current.ToString();
            }
        }

        return requireFinal ? uri.AbsoluteUri : current.ToString();
    }

    private static HttpClient CreateClient(IWebProxy? proxy = null)
    {
        var handler = SafeHttpTransport.CreateSocketsHandler(cookieContainer: SharedCookies, proxy: proxy);
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/125.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        return client;
    }
}
