using System.Collections.Concurrent;
using System.Net;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Utility;

namespace Shirobot.Plugin.MyParser.Downloading;

internal sealed class DownloadProbeService
{
    private static readonly HttpClient DirectProbeHttp = new(SafeHttpTransport.CreateHandler(DecompressionMethods.None))
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly ConcurrentDictionary<string, HttpClient> ProxiedProbeHttp = new(StringComparer.Ordinal);

    public async Task<(long? ContentLength, bool AcceptRanges)> ProbeAsync(
        HttpRangeDownloadRequest request,
        CancellationToken cancellationToken)
    {
        var http = string.IsNullOrWhiteSpace(request.HttpProxy)
            ? DirectProbeHttp
            : ProxiedProbeHttp.GetOrAdd(request.HttpProxy, address =>
                new HttpClient(HttpProxySettings.CreateHandler(address, DecompressionMethods.None))
                {
                    Timeout = Timeout.InfiniteTimeSpan,
                });
        using var httpRequest = request.CreateRequest(HttpMethod.Get, "bytes=0-0");
        using var response = await http.SendAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Report the final redirect target without signed query strings or Cookies.
            var endpoint = response.RequestMessage?.RequestUri ?? httpRequest.RequestUri;
            throw new HttpRequestException(
                $"{request.CreateHttpException(response.StatusCode).Message}: endpoint={endpoint?.GetLeftPart(UriPartial.Path)}",
                null, response.StatusCode);
        }

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            return (range?.Length, range is { From: 0, To: 0, Length: > 0 });
        }
        return (response.Content.Headers.ContentLength, false);
    }
}
