using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal static class QqMusicCardSender
{
    internal const long DefaultNetEaseAppId = 100495085;
    internal const string DefaultNetEaseAppName = "com.netease.cloudmusic";
    internal const string DefaultNetEaseAppSign = "da6b069da1e2982db3e386233f68d76d";

    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(90),
        MaxResponseContentBufferSize = 1024 * 1024,
    };

    internal static (long AppId, string AppName, string AppSign) ResolvePlatform(PluginConfig config)
    {
        var raw = config.MusicCardSignPlatform?.Trim();
        if (string.IsNullOrEmpty(raw))
            return (DefaultNetEaseAppId, DefaultNetEaseAppName, DefaultNetEaseAppSign);

        var parts = raw.Split('/');
        if (parts.Length != 3)
            throw new InvalidOperationException("音乐卡片自定义平台格式必须为 appid/appname/appsign。");

        var rawAppId = parts[0].Trim();
        var appName = parts[1].Trim();
        var appSign = parts[2].Trim();
        if (!long.TryParse(rawAppId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId <= 0)
            throw new InvalidOperationException("音乐卡片自定义平台中的 appid 必须是正整数。");
        if (appName.Length == 0 || appSign.Length == 0)
            throw new InvalidOperationException("音乐卡片自定义平台中的 appname 和 appsign 不能为空。");

        return (appId, appName, appSign);
    }

    public static async Task<string> RequestCardAsync(
        MessageEvent message,
        ParsedMedia media,
        string audioUrl,
        PluginConfig config,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(config.MusicCardSignUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("音乐卡片签名地址必须是 HTTP 或 HTTPS 地址。");

        var (appId, appName, appSign) = ResolvePlatform(config);
        var title = media.Title ?? media.MediaId;
        var singer = media.AuthorName ?? string.Empty;
        // shareMusic 的 musicSign.yaml 将歌曲信息展开到 POST 请求的顶层。
        var payload = new Dictionary<string, object?>
        {
            ["_platform"] = new
            {
                appid = appId,
                appname = appName,
                appsign = appSign,
            },
            ["title"] = title,
            ["singer"] = singer,
            ["url"] = string.IsNullOrWhiteSpace(media.SourceUrl) ? audioUrl : media.SourceUrl,
            ["audio"] = audioUrl,
            ["image"] = media.CoverUrl ?? string.Empty,
            ["prompt"] = $"[分享]{title}-{singer}",
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        var authLocation = string.IsNullOrWhiteSpace(config.MusicCardSignAuthLocation)
            ? "headers" : config.MusicCardSignAuthLocation.Trim().ToLowerInvariant();
        var authKey = config.MusicCardSignAuthKey?.Trim() ?? string.Empty;
        var authValue = config.MusicCardSignAuthValue ?? string.Empty;
        if (authKey.Length > 0 || authValue.Length > 0)
        {
            if (authKey.Length == 0 || string.IsNullOrWhiteSpace(authValue) || authLocation is not ("headers" or "query" or "json"))
                throw new InvalidOperationException("音乐卡片签名鉴权需要同时配置有效的位置、名称和值。");
            switch (authLocation)
            {
                case "headers": request.Headers.Add(authKey, authValue); break;
                case "query":
                    var builder = new UriBuilder(uri);
                    var query = System.Web.HttpUtility.ParseQueryString(builder.Query);
                    query[authKey] = authValue;
                    builder.Query = query.ToString();
                    request.RequestUri = builder.Uri;
                    break;
                case "json": payload.Add(authKey, authValue); break;
            }
        }

        request.Content = JsonContent.Create(payload);
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ReadCard(raw);
    }

    public static async Task SendCardAsync(
        IProviderHostServices host,
        MessageEvent message,
        string raw,
        CancellationToken cancellationToken)
    {
        var segment = new RawSegment("qq", "light_app", new QOutgoingLightApp(raw));
        cancellationToken.ThrowIfCancellationRequested();
        var sent = await host.SendSegmentsAsync(message, [segment]).ConfigureAwait(false);
        if (!sent.IsSuccess) throw new InvalidOperationException("QQ 音乐卡发送失败。");
    }

    private static string ReadCard(string raw)
    {
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("view", out _)
            && root.TryGetProperty("data", out var data))
        {
            root = data.ValueKind == JsonValueKind.Object && !data.TryGetProperty("view", out _)
                && data.TryGetProperty("card", out var card) ? card : data;
            raw = root.GetRawText();
        }

        // 只解开外层字符串，签名后的卡片原文不能重新序列化。
        using var inner = root.ValueKind == JsonValueKind.String ? JsonDocument.Parse(root.GetString()!) : null;
        if (inner is not null)
        {
            raw = root.GetString()!;
            root = inner.RootElement;
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("view", out var view) || !view.ValueEquals("music")
            || !root.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("music", out var music) || music.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("签名接口未返回 QQ 音乐卡 JSON（view=music、meta.music）。");

        return raw;
    }
}
