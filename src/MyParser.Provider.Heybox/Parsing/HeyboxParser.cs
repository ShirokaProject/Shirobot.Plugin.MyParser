using MyParser.Provider.Heybox.Models;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.Heybox.Parsing;

public sealed class HeyboxParser(PluginConfig config) : IDisposable
{
    private readonly HttpClient _http = CreateHttpClient(config);

    public static bool ContainsHeyboxUrl(string text) => HeyboxUrlParser.ContainsHeyboxUrl(text);

    public static bool LooksLikeCookie(string cookie) =>
        !string.IsNullOrWhiteSpace(cookie) && cookie.Contains('=')
        && (cookie.Contains(';') || cookie.Contains("heybox", StringComparison.OrdinalIgnoreCase)
                                || cookie.Contains("hkey", StringComparison.OrdinalIgnoreCase));

    public async Task<HeyboxParseResult> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        var sourceUrl = HeyboxUrlParser.ExtractHeyboxUrl(text)
                        ?? throw new HeyboxParseException("未找到小黑盒链接。");
        var linkId = HeyboxUrlParser.ExtractLinkId(sourceUrl)
                     ?? throw new HeyboxParseException("未找到小黑盒帖子 ID。");
        using var document = await HeyboxApiClient.GetPostAsync(
            _http, linkId, MyParserRuntime.HeyboxCookie, cancellationToken);
        return HeyboxPostReader.Read(document.RootElement, sourceUrl, linkId);
    }

    internal static string BuildAccountInfoUrl(string cookie)
    {
        cookie = cookie.Trim();
        if (cookie.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            cookie = cookie[7..].Trim();
        var heyboxId = cookie.Split(';', StringSplitOptions.TrimEntries)
            .FirstOrDefault(part => part.StartsWith("heybox_id=", StringComparison.OrdinalIgnoreCase))?[10..];
        if (!long.TryParse(heyboxId, out var id) || id <= 0) id = 0;
        return HeyboxSignature.CreateUri("/account/info/", new Dictionary<string, string?>
        {
            ["os_type"] = "web",
            ["app"] = "heybox",
            ["x_client_type"] = "weboutapp",
            ["x_os_type"] = "Windows",
            ["x_app"] = "heybox",
            ["heybox_id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).AbsoluteUri;
    }

    private static HttpClient CreateHttpClient(PluginConfig config) => new(SafeHttpTransport.CreatePlatformHandler(config, "heybox"))
    {
        Timeout = TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 60)),
    };

    public void Dispose() => _http.Dispose();
}
