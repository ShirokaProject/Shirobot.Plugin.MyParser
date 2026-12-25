using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.Downloading;

internal sealed class Downloader(DownloadProgressLogger progressLogger, PluginConfig config)
{
    private readonly DownloadProbeService _probeService = new();
    private readonly LightDlDownloadService _downloadService = new(progressLogger);

    public async Task<long> DownloadAsync(HttpRangeDownloadRequest request, CancellationToken cancellationToken = default)
    {
        var retries = Math.Clamp(config.MediaDownloadRetryCount, 0, 3);
        var probe = await ProbeAsync(request, retries, cancellationToken).ConfigureAwait(false);
        if (request.MaxBytes != long.MaxValue && probe.ContentLength is > 0 && probe.ContentLength > request.MaxBytes)
            throw request.CreateTooLargeException(probe.ContentLength.Value);

        return await _downloadService.DownloadAsync(request, probe, retries, cancellationToken).ConfigureAwait(false);
    }

    public Task<long> DownloadStreamAsync(HttpRangeDownloadRequest request, CancellationToken cancellationToken = default) =>
        DownloadAsync(request, cancellationToken);

    public Task<(long? ContentLength, bool AcceptRanges)> ProbeAsync(
        HttpRangeDownloadRequest request,
        CancellationToken cancellationToken) =>
        ProbeAsync(request, Math.Clamp(config.MediaDownloadRetryCount, 0, 3), cancellationToken);

    private Task<(long? ContentLength, bool AcceptRanges)> ProbeAsync(
        HttpRangeDownloadRequest request, int retryCount, CancellationToken cancellationToken) =>
        NetworkRetry.ExecuteAsync(async token =>
        {
            var seconds = Math.Clamp(config.RequestTimeoutSeconds, 5, 300);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                return await _probeService.ProbeAsync(request, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException($"媒体下载探测等待响应超过 {seconds} 秒。", ex);
            }
        }, retryCount, cancellationToken, "media_probe");
}
