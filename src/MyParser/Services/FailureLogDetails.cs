using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using ShiroBot.Model.QQ;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.Services;

internal static class FailureLogDetails
{
    public static string CreateDiagnosticId() => Guid.NewGuid().ToString("N")[..12];

    public static string Describe(Exception? exception, ProviderFailureKind kind = ProviderFailureKind.Unexpected, bool includeStack = false) =>
        Describe(exception, kind, out _, includeStack);

    public static string Describe(Exception? exception, ProviderFailureKind kind, out string? publicReason, bool includeStack = false)
    {
        if (exception is null)
        {
            var (code, description) = Classify([], kind);
            publicReason = code == "unknown" ? null : description;
            return ParseTaskLog.Reason(code, description);
        }

        var causes = new List<Exception>();
        for (var cause = exception; cause is not null && causes.Count < 8; cause = cause.InnerException)
            causes.Add(cause);

        var http = causes.OfType<HttpRequestException>().FirstOrDefault();
        var httpIo = causes.OfType<HttpIOException>().FirstOrDefault();
        var socket = causes.OfType<SocketException>().FirstOrDefault();
        var qq = causes.OfType<QPlatformException>().FirstOrDefault();
        var response = causes.OfType<DeliveryResponseException>().FirstOrDefault();
        var (reason, descriptionText) = Classify(causes, kind, http, socket, qq, response);
        publicReason = reason == "unknown" ? null : descriptionText;
        var details = new List<string> { ParseTaskLog.Reason(reason, descriptionText) };
        if (http?.StatusCode is { } status) details.Add($"http_status={(int)status}");
        if (http is { StatusCode: null }) details.Add($"http_error={http.HttpRequestError}");
        if (httpIo is not null) details.Add($"http_io_error={httpIo.HttpRequestError}");
        if (socket is not null) details.Add($"socket_error={socket.SocketErrorCode}");
        if (qq?.ErrorCode is { } platformCode) details.Add($"platform_code={platformCode}");
        if (qq is not null)
        {
            details.Add($"operation={qq.Operation}");
            if (!string.IsNullOrWhiteSpace(qq.Detail)) details.Add($"platform_detail={SingleLine(qq.Detail)}");
        }
        if (response is not null) details.Add($"operation={response.Operation}");

        details.Add($"exception={FormatCause(exception)}");
        foreach (var cause in causes.Skip(1))
            details.Add($"cause={FormatCause(cause)}");
        if (includeStack)
        {
            var traces = causes.Where(cause => !string.IsNullOrWhiteSpace(cause.StackTrace))
                .Select(cause => $"{cause.GetType().Name}:\n{cause.StackTrace}");
            var stack = string.Join("\n", traces);
            if (stack.Length > 0)
                details.Add($"stack=\n{(stack.Length > 12000 ? stack[..12000] + "…" : stack)}");
        }

        return string.Join(", ", details);
    }

    private static (string Code, string Description) Classify(List<Exception> causes, ProviderFailureKind kind,
        HttpRequestException? http = null, SocketException? socket = null, QPlatformException? qq = null,
        DeliveryResponseException? response = null)
    {
        if (kind == ProviderFailureKind.AuthenticationRequired) return ("authentication_required", "平台要求登录，或当前登录状态不可用");
        if (kind == ProviderFailureKind.UnsupportedContent) return ("unsupported_content", "暂不支持这类作品");
        if (causes.Any(cause => cause is AuthenticationException) || http?.HttpRequestError == HttpRequestError.SecureConnectionError)
            return ("network_tls", "无法建立安全连接（TLS 握手或证书错误）");
        if (http?.StatusCode is { } status)
            return status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ("http_access_denied", $"服务拒绝访问（HTTP {(int)status}）"),
                HttpStatusCode.TooManyRequests => ("http_rate_limited", "请求太频繁，服务已限流（HTTP 429）"),
                HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => ("http_timeout", $"服务处理请求超时（HTTP {(int)status}）"),
                _ when (int)status >= 500 => ("http_server_error", $"服务端返回错误（HTTP {(int)status}）"),
                _ => ("http_rejected", $"请求未成功（HTTP {(int)status}）"),
            };
        if (http?.HttpRequestError == HttpRequestError.NameResolutionError
            || socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
            return ("network_dns", "DNS 无法解析目标域名");
        if (kind == ProviderFailureKind.Timeout || socket?.SocketErrorCode == SocketError.TimedOut
            || causes.Any(cause => cause is TimeoutException or TaskCanceledException))
            return ("timeout", "等待操作完成超时");
        if (http?.HttpRequestError == HttpRequestError.InvalidResponse)
            return ("http_invalid_response", "发送接口返回的响应格式不完整或无效");
        if (http?.HttpRequestError == HttpRequestError.ResponseEnded
            || causes.Any(cause => cause is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }))
            return ("http_response_ended", "服务器响应在传输完成前中断");
        if (socket?.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            return ("connection_interrupted", "网络连接被重置或中断");
        if (http is not null || socket is not null) return ("network_error", "网络连接或响应传输失败");
        if (qq is QPermissionDeniedException) return ("platform_permission_denied", "QQ 平台拒绝操作，权限不足");
        if (qq is QLimitExceededException) return ("platform_limit_exceeded", "达到 QQ 平台的操作次数限制");
        if (qq is not null) return ("platform_rejected", "QQ 平台拒绝了操作");
        if (response is not null) return response.IsUnconfirmed
            ? ("delivery_unconfirmed", "没有收到送达或发布回执，无法确认结果")
            : ("adapter_rejected", "消息适配器报告操作失败");
        if (causes.Any(cause => cause is FileNotFoundException or DirectoryNotFoundException)) return ("local_file_missing", "找不到所需的本地文件或目录");
        if (causes.Any(cause => cause is UnauthorizedAccessException)) return ("local_access_denied", "没有权限访问本地文件或目录");
        if (causes.Any(cause => cause is NotSupportedException)) return ("operation_unsupported", "当前环境或适配器不支持这项操作");
        if (causes.Any(cause => cause is JsonException or InvalidDataException or FormatException)) return ("invalid_data", "收到的数据或媒体文件格式不符合预期");
        if (causes.Any(cause => cause is NullReferenceException or IndexOutOfRangeException or NotImplementedException))
            return ("plugin_error", "插件内部发生异常");
        if (causes.Any(cause => cause is IOException)) return ("io_error", "文件或数据流读写失败");
        if (kind == ProviderFailureKind.Parse) return causes.Count == 0
            ? ("provider_returned_no_media", "没有解析到可用的作品数据")
            : ("provider_parse_error", "解析作品数据时发生异常");
        return ("unknown", "暂时无法确定原因");
    }

    public static string SingleLine(string detail)
    {
        const int maxLength = 1200;
        var line = detail.ReplaceLineEndings(" ");
        return line.Length > maxLength ? line[..maxLength] + "…" : line;
    }

    private static string FormatCause(Exception exception) =>
        $"{exception.GetType().FullName}: {SingleLine(exception.Message)}";
}
