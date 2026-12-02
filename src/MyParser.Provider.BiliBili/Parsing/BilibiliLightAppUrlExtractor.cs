using System.Text.Json;
using ShiroBot.SDK.Models;
using ShiroBot.Model.QQ;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.BiliBili.Parsing;

internal static partial class BilibiliLightAppUrlExtractor
{
    public static string? ExtractParseText(IncomingMessage message)
    {
        var parts = new List<string>();
        parts.AddRange(GetTextSegments(message));
        foreach (var app in GetLightAppSegments(message))
        {
            parts.AddRange(ExtractBilibiliUrls(app));
        }

        return parts.Count == 0 ? null : string.Join(' ', parts.Where(i => !string.IsNullOrWhiteSpace(i)));
    }

    internal static string? ExtractCardUrl(QIncomingMessage message) => ExtractCardUrl(message.Segments);

    internal static string? ExtractCardUrl(IEnumerable<QIncomingSegment> segments) =>
        segments.OfType<QIncomingLightApp>().SelectMany(ExtractBilibiliUrls).FirstOrDefault();

    private static IEnumerable<string> ExtractBilibiliUrls(QIncomingLightApp app)
    {
        if (string.IsNullOrWhiteSpace(app.JsonPayload))
        {
            yield break;
        }

        var preferred = new List<string>();
        var all = new List<string>();
        string? officialUrl = null;
        try
        {
            using var json = JsonDocument.Parse(app.JsonPayload);
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("ark_type", out var arkType)
                && arkType.ValueKind == JsonValueKind.String
                && arkType.ValueEquals("miniapp"))
            {
                officialUrl = ExtractOfficialMiniAppUrl(json.RootElement);
            }
            else
            {
                CollectUrls(json.RootElement, null, preferred, all);
            }
        }
        catch (JsonException)
        {
            all.AddRange(ExtractUrls(app.JsonPayload));
        }

        if (officialUrl is not null)
        {
            yield return officialUrl;
            yield break;
        }

        var matches = preferred.Where(BilibiliUrlParser.ContainsBilibiliUrl).ToArray();
        var source = matches.Length > 0 ? matches : all.Where(BilibiliUrlParser.ContainsBilibiliUrl);
        foreach (var url in source.Distinct(StringComparer.Ordinal))
        {
            yield return url;
        }
    }

    private static string? ExtractOfficialMiniAppUrl(JsonElement ark)
    {
        if (!ark.TryGetProperty("fields", out var fields)
            || fields.ValueKind != JsonValueKind.Object
            || !fields.TryGetProperty("jump_url", out var jumpUrl)
            || jumpUrl.ValueKind != JsonValueKind.String)
            return null;

        var target = jumpUrl.GetString()?.Trim();
        if (string.IsNullOrEmpty(target)) return null;
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri)
            && (uri.Scheme is "http" or "https")
            && ShareLinkDomains.IsPlatformHost(SharePlatform.Bilibili, uri.IdnHost))
            return target;

        if (uri is not null && uri.Scheme == "bilibili" && uri.Host == "video")
            return BilibiliUrlParser.NormalizeStandaloneVideoId(uri.AbsolutePath.Trim('/'));

        return null;
    }

    private static void CollectUrls(JsonElement element, string? propertyName, List<string> preferred, List<string> all)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectUrls(property.Value, property.Name, preferred, all);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectUrls(item, propertyName, preferred, all);
                }
                break;
            case JsonValueKind.String:
                var value = element.GetString();
                if (string.IsNullOrWhiteSpace(value))
                {
                    break;
                }

                var urls = ExtractUrls(value).ToArray();
                all.AddRange(urls);
                if (IsPreferredUrlField(propertyName))
                {
                    preferred.AddRange(urls);
                }
                break;
        }
    }

    private static bool IsPreferredUrlField(string? propertyName)
    {
        return propertyName is not null && propertyName switch
        {
            "qqdocurl" => true,
            "docurl" => true,
            "jumpUrl" => true,
            "jump_url" => true,
            "webpageUrl" => true,
            "webpage_url" => true,
            "pageUrl" => true,
            "page_url" => true,
            "shareUrl" => true,
            "share_url" => true,
            "targetUrl" => true,
            "target_url" => true,
            _ => false,
        };
    }

    private static IEnumerable<string> ExtractUrls(string value)
    {
        value = value.Replace("\\/", "/", StringComparison.Ordinal);
        foreach (var url in BilibiliUrlMatcher.ExtractHttpUrls(value))
        {
            yield return url;
        }
    }

    private static IEnumerable<string> GetTextSegments(IncomingMessage message) =>
        message.Segments.OfType<TextSegment>().Select(i => i.Text);

    private static IEnumerable<QIncomingLightApp> GetLightAppSegments(IncomingMessage message) =>
        message.Raw is QIncomingMessage qqMessage
            ? qqMessage.Segments.OfType<QIncomingLightApp>()
            : message.Segments.OfType<RawSegment>().Select(segment => segment.Payload).OfType<QIncomingLightApp>();
}
