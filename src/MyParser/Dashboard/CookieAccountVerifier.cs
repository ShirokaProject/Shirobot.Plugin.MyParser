using System.Net;
using System.Text.Json;
using MyParser.Provider.BiliBili.Infrastructure;
using MyParser.Provider.Douyin.Infrastructure;
using MyParser.Provider.Heybox.Parsing;
using MyParser.Provider.NetEaseCloudMusic.Infrastructure;
using MyParser.Provider.WeixinChannels.Infrastructure;
using ShiroBot.SDK.Dashboard;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Utility;

namespace Shirobot.Plugin.MyParser.Dashboard;

internal sealed record CookieAccountProfile(string Name, DashboardFile? Avatar);

internal static class CookieAccountVerifier
{
    private const int AvatarMaxBytes = 512 * 1024;

    public static async Task<CookieAccountProfile?> VerifyAsync(string providerId, string cookie, string? httpProxy, CancellationToken cancellationToken)
    {
        var proxy = HttpProxySettings.Create(httpProxy);
        using var http = new HttpClient(SafeHttpTransport.CreateSocketsHandler(proxy: proxy))
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        using var request = CreateRequest(providerId, cookie);
        request.Headers.TryAddWithoutValidation("Cookie", cookie.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) ? cookie[7..].Trim() : cookie);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        response.EnsureSuccessStatusCode();

        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken).ConfigureAwait(false);
        var (name, avatarUrl) = ParseProfile(providerId, json.RootElement);
        if (string.IsNullOrWhiteSpace(name)) return null;
        return new CookieAccountProfile(name, await TryFetchAvatarAsync(avatarUrl, proxy, cancellationToken).ConfigureAwait(false));
    }

    private static HttpRequestMessage CreateRequest(string providerId, string cookie)
    {
        var (url, referer, userAgent) = providerId switch
        {
            "bilibili" => (BilibiliConstants.NavApi, BilibiliConstants.Origin + "/", DouyinConstants.UserAgent),
            "douyin" => (DouyinProfileUrl(), DouyinConstants.HomeUrl + "friend", DouyinConstants.UserAgent),
            "neteasecloudmusic" => ("https://music.163.com/api/nuser/account/get", NetEaseHttp.Referer, NetEaseHttp.UserAgent),
            "heybox" => (HeyboxParser.BuildAccountInfoUrl(cookie), "https://www.xiaoheihe.cn/", DouyinConstants.UserAgent),
            "weixinchannels" => (WeixinChannelsConstants.YuanbaoOrigin + "/api/getuserinfo",
                WeixinChannelsConstants.YuanbaoOrigin + "/", WeixinChannelsConstants.UserAgent),
            _ => throw new ArgumentOutOfRangeException(nameof(providerId)),
        };
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (providerId == "douyin")
        {
            DouyinRequestHeaders.ApplyDefaultHeaders(request, referer);
            return request;
        }
        request.Headers.Referrer = new Uri(referer);
        request.Headers.UserAgent.ParseAdd(userAgent);
        if (providerId is "heybox" or "weixinchannels")
            request.Headers.Add("Origin", request.Headers.Referrer.GetLeftPart(UriPartial.Authority));
        return request;
    }

    private static string DouyinProfileUrl()
    {
        const string query = "device_platform=webapp&aid=6383&channel=channel_pc_web";
        var signature = ABogusSigner.Sign(query, DouyinConstants.UserAgent);
        return DouyinConstants.HomeUrl + "aweme/v1/web/user/profile/self/?" + query + "&a_bogus=" + Uri.EscapeDataString(signature);
    }

    internal static (string? Name, string? AvatarUrl) ParseProfile(string providerId, JsonElement root)
    {
        switch (providerId)
        {
            case "bilibili":
                var bili = Property(root, "data");
                return Property(bili, "isLogin").ValueKind == JsonValueKind.True
                    ? (Text(bili, "uname"), Text(bili, "face")) : default;
            case "douyin":
                var user = Property(root, "user");
                var urls = Property(Property(user, "avatar_thumb"), "url_list");
                return HasCode(root, "status_code", 0) && (HasId(user, "uid") || HasId(user, "sec_uid"))
                    ? (Text(user, "nickname"), urls.ValueKind == JsonValueKind.Array
                        ? urls.EnumerateArray().Where(element => element.ValueKind == JsonValueKind.String)
                            .Select(element => element.GetString()).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) : null)
                    : default;
            case "neteasecloudmusic":
                var music = Property(root, "profile");
                return HasCode(root, "code", 200) && HasId(music, "userId")
                    ? (Text(music, "nickname"), Text(music, "avatarUrl")) : default;
            case "heybox":
                var result = Property(root, "result");
                var profile = Property(result, "profile");
                return Text(root, "status") == "ok" && HasId(Property(result, "account_detail"), "userid")
                    ? (Text(profile, "nickname"), Text(profile, "avatar")) : default;
            case "weixinchannels":
                var yuanbao = Property(root, "data");
                if (yuanbao.ValueKind != JsonValueKind.Object) yuanbao = root;
                if (Property(yuanbao, "anonUser").ValueKind == JsonValueKind.True ||
                    Property(yuanbao, "AnonUser").ValueKind == JsonValueKind.True || !HasId(yuanbao, "userId"))
                    return default;
                return (Text(yuanbao, "nickName") ?? Text(yuanbao, "nickname") ?? Text(yuanbao, "userNickName") ??
                    Text(yuanbao, "userName") ?? Text(yuanbao, "name"),
                    Text(yuanbao, "userAvatar") ?? Text(yuanbao, "avatarUrl") ?? Text(yuanbao, "headImgUrl") ??
                    Text(yuanbao, "avatar") ?? Text(yuanbao, "headUrl") ?? Text(yuanbao, "userImage"));
            default:
                return default;
        }
    }

    private static async Task<DashboardFile?> TryFetchAvatarAsync(string? url, IWebProxy? proxy, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !SafeHttpTransport.IsAllowedUri(uri)) return null;
        if (uri.Scheme == "http") uri = new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
        try
        {
            // Avatar requests carry no account headers and use the shared public-address transport.
            using var http = new HttpClient(SafeHttpTransport.CreateRedirectHandler(SafeHttpTransport.CreateSocketsHandler(proxy: proxy)))
            {
                Timeout = TimeSpan.FromSeconds(5),
                MaxResponseContentBufferSize = AvatarMaxBytes,
            };
            using var response = await http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || type is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif" or "image/avif"))
                return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return bytes.Length > 0 ? DashboardFile.FromBytes(bytes, type) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
    }

    private static JsonElement Property(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var element) ? element : default;

    private static string? Text(JsonElement json, string name)
    {
        var value = Property(json, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static bool HasCode(JsonElement json, string name, int expected)
    {
        var value = Property(json, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var code) && code == expected;
    }

    private static bool HasId(JsonElement json, string name)
    {
        var value = Property(json, name);
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out var id) && id > 0,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()) && value.GetString() != "0",
            _ => false,
        };
    }
}
