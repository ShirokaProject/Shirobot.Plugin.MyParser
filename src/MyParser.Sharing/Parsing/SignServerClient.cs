using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Shirobot.Plugin.MyParser.Parsing;

/// <summary>
/// Generic HTTP sign-server client shared across providers (e.g. /v1/sign/dy/, /v1/sign/xhs/).
/// </summary>
public static class SignServerClient
{
    public sealed record AppDeviceProfile(string DeviceId, string Iid, string UserAgent,
        IReadOnlyDictionary<string, string> Query);

    public static async Task<AppDeviceProfile> GetDeviceProfileAsync(string? baseUrl, string route,
        CancellationToken cancellationToken)
    {
        using var response = await SignHttpClient.GetAsync(BuildEndpointUrl(baseUrl, route), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var root = document.RootElement;
        if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0
            || !root.TryGetProperty("data", out var data)
            || !data.TryGetProperty("device_profile", out var profile) || profile.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Sign 服务未提供设备请求配置（device_profile），请更新签名服务。");
        string Required(JsonElement source, string name)
        {
            if (!source.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(value.GetString()))
                throw new InvalidOperationException($"Sign 服务设备配置缺少 {name}。");
            return value.GetString()!;
        }
        var query = new Dictionary<string, string>();
        foreach (var key in new[] { "ac", "channel", "device_type", "device_brand", "language", "os_api", "os_version", "resolution", "dpi" })
            query[key] = Required(profile, key);
        return new AppDeviceProfile(Required(data, "device_id"), Required(data, "iid"), Required(profile, "user_agent"), query);
    }

    private static readonly HttpClient SignHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    public static string BuildEndpointUrl(string? baseUrl, string route)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("未提供通用 Sign 服务地址。");
        }

        var trimmedBase = baseUrl.Trim().TrimEnd('/');
        var normalizedRoute = route.StartsWith('/') ? route : "/" + route;
        // Allow callers who accidentally entered the full route to still work.
        if (trimmedBase.EndsWith(normalizedRoute.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            return trimmedBase.EndsWith('/') ? trimmedBase : trimmedBase + "/";
        }

        return trimmedBase + normalizedRoute;
    }

    public static async Task<IReadOnlyDictionary<string, string>> SignAsync(
        string? baseUrl,
        string route,
        string targetUrl,
        string method,
        IReadOnlyDictionary<string, string> headers,
        byte[]? bodyBytes,
        CancellationToken cancellationToken)
    {
        var endpointUrl = BuildEndpointUrl(baseUrl, route);
        var payload = new Dictionary<string, object?>
        {
            ["url"] = targetUrl,
            ["method"] = method,
            ["headers"] = headers,
        };
        if (bodyBytes is { Length: > 0 })
        {
            payload["body_base64"] = Convert.ToBase64String(bodyBytes);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await SignHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Sign 服务返回 HTTP {(int)response.StatusCode}：{raw}");
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (!root.TryGetProperty("code", out var codeEl) || codeEl.GetInt32() != 0
            || !root.TryGetProperty("data", out var dataEl)
            || !dataEl.TryGetProperty("headers", out var headersEl)
            || headersEl.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Sign 服务返回格式无效。");
        }

        var signedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in headersEl.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                signedHeaders[prop.Name] = prop.Value.GetString() ?? string.Empty;
            }
        }

        return signedHeaders;
    }

    public static async Task<(string DeviceId, string Iid)> GetDeviceAsync(
        string? baseUrl,
        string route,
        CancellationToken cancellationToken)
    {
        var endpointUrl = BuildEndpointUrl(baseUrl, route);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpointUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await SignHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Sign 服务返回 HTTP {(int)response.StatusCode}：{raw}");
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (!root.TryGetProperty("code", out var codeEl) || codeEl.GetInt32() != 0
            || !root.TryGetProperty("data", out var dataEl)
            || dataEl.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Sign 服务设备接口返回格式无效。");
        }

        var deviceId = dataEl.TryGetProperty("device_id", out var didEl) ? didEl.GetString() : null;
        var iid = dataEl.TryGetProperty("iid", out var iidEl) ? iidEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(iid))
        {
            throw new InvalidOperationException("Sign 服务未返回有效的 device_id 或 iid。");
        }

        return (deviceId.Trim(), iid.Trim());
    }
}
