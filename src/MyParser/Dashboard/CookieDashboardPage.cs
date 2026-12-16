using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.SDK.Dashboard;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.Dashboard;

internal sealed class CookieDashboardPage(ProviderSettingsMonitor settings)
{
    private readonly ConcurrentDictionary<string, VerifiedAccount> _accounts = new(StringComparer.Ordinal);

    public IDisposable Register(IPluginDashboard dashboard) =>
        dashboard.AddWebPage("cookies", "Cookie 管理", new DashboardWebPage(typeof(CookieDashboardPage).Assembly, "dashboard/cookies/")
        {
            Icon = "key",
            StrictDom = true,
            Confirmations = new Dictionary<string, string> { ["clear"] = "清除这个平台的 Cookie？" },
            HandleAsync = HandleAsync,
        });

    public async Task<JsonNode?> HandleAsync(string action, JsonNode? arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (action == "list")
            return new JsonObject { ["platforms"] = new JsonArray(settings.CookieDescriptors.Select(ReadAccount).ToArray()) };
        if (arguments is not JsonObject input || ReadString(input, "provider") is not { } id ||
            settings.CookieDescriptors.FirstOrDefault(item => item.ProviderId == id) is not { } descriptor)
            return new JsonObject { ["error"] = "请选择有效的平台。" };

        if (action == "avatar")
            return GetAvatar(descriptor, ReadString(input, "file"));

        var result = action switch
        {
            "save" => UpdateCookie(descriptor, CookieFileStore.Normalize(ReadString(input, "cookie")), clear: false),
            "clear" => UpdateCookie(descriptor, string.Empty, clear: true),
            "verify" => await VerifyAccountAsync(descriptor, cancellationToken).ConfigureAwait(false),
            _ => DashboardResult.Error("未知操作。"),
        };
        return new JsonObject
        {
            ["platform"] = ReadAccount(descriptor),
            [result.Ok ? "message" : "error"] = result.Message,
        };
    }

    private JsonObject ReadAccount(ProviderCookieDescriptor descriptor)
    {
        var state = new JsonObject
        {
            ["id"] = descriptor.ProviderId,
            ["name"] = descriptor.DisplayName,
            ["configured"] = false,
        };
        try
        {
            var cookie = settings.ReadCookie(descriptor);
            state["configured"] = cookie.Length > 0;
            if (cookie.Length == 0)
                state["status"] = "未配置";
            else if (!ProviderSettingsMonitor.IsValid(descriptor, cookie))
                state["status"] = "格式无效";
            else if (GetVerifiedAccount(descriptor, cookie) is { } account)
            {
                state["status"] = "已验证";
                state["account"] = account.Profile.Name;
                if (account.Profile.Avatar is not null)
                    state["avatar"] = account.AvatarId;
            }
            else
                state["status"] = "待验证";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            state["status"] = "读取失败";
        }
        return state;
    }

    private DashboardResult UpdateCookie(ProviderCookieDescriptor descriptor, string cookie, bool clear)
    {
        if (!clear && cookie.Length == 0)
            return DashboardResult.Error("请输入新的 Cookie。");

        try
        {
            settings.UpdateCookie(descriptor, cookie);
            _accounts.TryRemove(descriptor.ProviderId, out _);
            return DashboardResult.Done(clear ? "Cookie 已清除。" : "Cookie 已保存。");
        }
        catch (ArgumentException error)
        {
            return DashboardResult.Error(error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return DashboardResult.Error("无法保存 Cookie，请检查插件目录权限。");
        }
    }

    private async Task<DashboardResult> VerifyAccountAsync(ProviderCookieDescriptor descriptor, CancellationToken cancellationToken)
    {
        string cookie;
        try { cookie = settings.ReadCookie(descriptor); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return DashboardResult.Error("无法读取 Cookie 文件。");
        }
        if (cookie.Length == 0) return DashboardResult.Error("请先保存已登录账号的 Cookie。");
        if (!ProviderSettingsMonitor.IsValid(descriptor, cookie)) return DashboardResult.Error("Cookie 格式无效，请重新保存。");

        try
        {
            var profile = await CookieAccountVerifier.VerifyAsync(descriptor.ProviderId, cookie, settings.GetHttpProxy(descriptor.ProviderId), cancellationToken).ConfigureAwait(false);
            if (!string.Equals(cookie, settings.ReadCookie(descriptor), StringComparison.Ordinal))
                return DashboardResult.Error("Cookie 已更新，请重新验证账号。");
            if (profile is null)
            {
                _accounts.TryRemove(descriptor.ProviderId, out _);
                return DashboardResult.Error("平台未返回登录账号，请确认 Cookie 来自已登录的页面。");
            }
            _accounts[descriptor.ProviderId] = new VerifiedAccount(Fingerprint(cookie), Guid.NewGuid().ToString("N"), profile);
            return DashboardResult.Done("账号验证成功。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return DashboardResult.Error("账号验证超时，请稍后重试。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or UnauthorizedAccessException)
        {
            return DashboardResult.Error("无法读取平台账号信息，请稍后重试。");
        }
    }

    private JsonNode? GetAvatar(ProviderCookieDescriptor descriptor, string? fileId)
    {
        try
        {
            var account = GetVerifiedAccount(descriptor, settings.ReadCookie(descriptor));
            if (account is not null && account.AvatarId == fileId && account.Profile.Avatar is { Content: { } bytes } avatar)
                return JsonValue.Create($"data:{avatar.ContentType};base64,{Convert.ToBase64String(bytes)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private VerifiedAccount? GetVerifiedAccount(ProviderCookieDescriptor descriptor, string cookie) =>
        _accounts.TryGetValue(descriptor.ProviderId, out var account) && account.CookieFingerprint == Fingerprint(cookie)
            ? account : null;

    private static string? ReadString(JsonObject arguments, string key) =>
        arguments[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Fingerprint(string cookie) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cookie)));

    private sealed record VerifiedAccount(string CookieFingerprint, string AvatarId, CookieAccountProfile Profile);
}
