using System.Text.Json;

namespace MyParser.Provider.Heybox.Parsing;

internal static class HeyboxApiClient
{
    internal static Task<JsonDocument> GetPostAsync(
        HttpClient http, string linkId, string cookie, CancellationToken cancellationToken) =>
        GetAsync(http, () => HeyboxSignature.CreateUri("/bbs/app/link/tree", new Dictionary<string, string?>
        {
            ["os_type"] = "web",
            ["app"] = "heybox",
            ["client_type"] = "web",
            ["version"] = "999.0.4",
            ["web_version"] = "2.5",
            ["x_client_type"] = "web",
            ["x_app"] = "heybox_website",
            ["heybox_id"] = "",
            ["x_os_type"] = "Windows",
            ["device_info"] = "Chrome",
            ["link_id"] = linkId,
            ["owner_only"] = "1",
        }), cookie, cancellationToken);

    internal static async Task<JsonDocument> GetAsync(
        HttpClient http, Func<Uri> createUri, string cookie, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = await HeyboxDeviceToken.FetchAsync(http, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, createUri());
        request.Headers.TryAddWithoutValidation("User-Agent", HeyboxDeviceToken.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Cookie", WithToken(cookie, token));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        var root = document.RootElement;
        var status = root.ValueKind == JsonValueKind.Object
                     && root.TryGetProperty("status", out var statusElement)
                     && statusElement.ValueKind == JsonValueKind.String ? statusElement.GetString() : null;
        if (status == "ok") return document;
        document.Dispose();
        throw status switch
        {
            "login" or "relogin" => new HeyboxParseException("小黑盒需要登录，请更新 Cookie。",
                failureKind: Shirobot.Plugin.MyParser.Parsing.ProviderFailureKind.AuthenticationRequired),
            "show_captcha" => new HeyboxParseException("小黑盒需要验证码。"),
            "lack_token" => new HeyboxParseException("小黑盒设备 token 无效。"),
            "failed" => new HeyboxParseException("小黑盒请求失败。"),
            _ => new HeyboxParseException($"小黑盒 API 返回异常：{status ?? "无效响应"}。"),
        };
    }

    internal static string WithToken(string cookie, string token) =>
        string.Join("; ", CookieParts(cookie)
            .Where(part => !IsToken(part))
            .Append("x_xhh_tokenid=" + token));

    private static bool IsToken(string part) =>
        part.StartsWith("x_xhh_tokenid=", StringComparison.OrdinalIgnoreCase);

    private static string[] CookieParts(string cookie)
    {
        cookie = cookie.Trim();
        if (cookie.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            cookie = cookie[7..].Trim();
        return cookie.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
}
