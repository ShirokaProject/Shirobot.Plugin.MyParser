using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser;

internal sealed class ProviderSettingsMonitor(IBotContext context, PluginConfig config)
{
    private IReadOnlyList<ProviderCookieDescriptor> _cookieDescriptors = [];
    private readonly Lock _cookieLock = new();
    private CookieFileStore? _cookieFiles;

    public IReadOnlyList<ProviderCookieDescriptor> CookieDescriptors => _cookieDescriptors;

    public string? GetHttpProxy(string providerId) => config.GetHttpProxy(providerId);

    public string PluginDirectory => string.IsNullOrWhiteSpace(context.PluginDirectory)
        ? Path.GetDirectoryName(context.Config.ConfigPath) ?? AppContext.BaseDirectory
        : context.PluginDirectory;

    public void InitializeRuntimeDirectories()
    {
        DiagnosticLog.Configure(() => config.DevelopmentMode);
        Directory.CreateDirectory(PluginDirectory);
        MyParserRuntime.DouyinCookie = string.Empty;
        MyParserRuntime.BilibiliCookie = string.Empty;
        MyParserRuntime.NetEaseCloudMusicCookie = string.Empty;
        MyParserRuntime.TemporaryDirectoryFactory = () => context.CreateTempDirectory(TimeSpan.FromHours(6));
    }

    public void LoadCookies(IEnumerable<ProviderCookieDescriptor> descriptors)
    {
        lock (_cookieLock)
        {
            var files = new CookieFileStore(PluginDirectory);
            files.MigrateLegacyConfig(context.Config.Load<LegacyCookieConfig>, context.Config.Save);
            _cookieDescriptors = descriptors.ToArray();
            _cookieFiles = files;
        }
        ReloadCookies();
    }

    public void ReloadCookies()
    {
        lock (_cookieLock)
        {
            if (_cookieFiles is null) return;
            foreach (var descriptor in _cookieDescriptors)
            {
                var cookie = _cookieFiles.Read(descriptor.FileName);
                if (!IsValid(descriptor, cookie))
                {
                    descriptor.ApplyCookie(string.Empty);
                    BotLog.Warning($"MyParser {descriptor.DisplayName} Cookie 格式无效，请在 Cookie 管理页面更新。");
                    continue;
                }
                descriptor.ApplyCookie(cookie);
            }
        }
    }

    public string ReadCookie(ProviderCookieDescriptor descriptor)
    {
        lock (_cookieLock)
            return _cookieFiles!.Read(descriptor.FileName);
    }

    public void UpdateCookie(ProviderCookieDescriptor descriptor, string cookie)
    {
        if (!IsValid(descriptor, cookie))
            throw new ArgumentException(descriptor.InvalidHint ?? "Cookie 格式无效，请粘贴完整的请求头值。");

        lock (_cookieLock)
        {
            _cookieFiles!.Write(descriptor.FileName, cookie);
            descriptor.ApplyCookie(cookie);
        }
    }

    internal static bool IsValid(ProviderCookieDescriptor descriptor, string cookie) =>
        cookie.Length == 0 || (!cookie.Any(char.IsControl) && (descriptor.ValidateCookie?.Invoke(cookie) ?? true));
}
