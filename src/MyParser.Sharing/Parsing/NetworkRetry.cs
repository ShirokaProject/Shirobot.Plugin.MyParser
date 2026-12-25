using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Shirobot.Plugin.MyParser.Parsing;

/// <summary>Retries transient network operations before any chat delivery occurs.</summary>
public static class NetworkRetry
{
    public static Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation,
        int retryCount, CancellationToken cancellationToken = default) =>
        ExecuteAsync(operation, retryCount, cancellationToken, stage: null);

    internal static async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation,
        int retryCount, CancellationToken cancellationToken, string? stage)
    {
        var retries = Math.Clamp(retryCount, 0, 5);
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return await operation(cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (attempt < retries && !cancellationToken.IsCancellationRequested && IsTransient(ex))
            {
                var baseDelay = Math.Min(500 * (1 << attempt), 3000);
                var delay = TimeSpan.FromMilliseconds(Math.Min(baseDelay * (0.8 + Random.Shared.NextDouble() * 0.4), 3000));
                if (stage is not null)
                {
                    var cause = ex.GetBaseException();
                    ParseTaskLog.Warning($"遇到临时网络故障，准备重试: stage={stage}, retry={attempt + 1}/{retries}, delay_ms={delay.TotalMilliseconds:F0}, error={ex.Message}, cause={cause.GetType().Name}: {cause.Message}");
                }
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static bool IsTransient(Exception exception)
    {
        // Authentication/certificate failures need configuration changes, not retries.
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is AuthenticationException or IProviderClassifiedException) return false;

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException or TaskCanceledException) return true;
            if (current is SocketException socket && socket.SocketErrorCode is
                SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.ConnectionRefused
                or SocketError.TimedOut or SocketError.NetworkDown or SocketError.NetworkUnreachable
                or SocketError.HostDown or SocketError.HostUnreachable or SocketError.HostNotFound
                or SocketError.TryAgain or SocketError.NotConnected or SocketError.Shutdown) return true;
            if (current is HttpRequestException http)
            {
                if (http.StatusCode is { } status)
                    return IsTransientStatus(status);
                if (http.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                    or HttpRequestError.ResponseEnded || http.InnerException is IOException) return true;
            }
        }
        return false;
    }

    internal static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
