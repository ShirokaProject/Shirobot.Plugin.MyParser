using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyParser.Provider.Douyin.Models;
using static MyParser.Provider.Douyin.Parsing.DouyinParseHelpers;

namespace MyParser.Provider.Douyin.Services;

internal static partial class DouyinMusicService
{
    internal static DouyinParseResult? TryParsePage(string html, string musicId)
    {
        foreach (Match match in SsrScript().Matches(html))
        {
            var payload = match.Groups["json"].Value.Trim();
            if (payload.StartsWith('%')) payload = Uri.UnescapeDataString(payload);
            if (ParseSsrPayload(payload, musicId) is { } result) return result;
        }
        foreach (Match match in SsrAssignment().Matches(html))
        {
            if (ParseSsrPayload(match.Groups["json"].Value, musicId) is { } result) return result;
        }
        return null;
    }

    private static DouyinParseResult? ParseSsrPayload(string payload, string musicId)
    {
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(payload));
            using var document = JsonDocument.ParseValue(ref reader);
            return FindMusic(document.RootElement, musicId) is { } music ? MapMusic(music, musicId) : null;
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement? FindMusic(JsonElement value, string musicId)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in value.EnumerateObject())
            {
                if (field.Name is "music_info" or "musicInfo" or "musicDetail" or "music"
                    && MusicId(field.Value) == musicId
                    && (Text(field.Value, "title") is not null || ReadUrl(field.Value, "play_url") is not null))
                    return field.Value;
                if (FindMusic(field.Value, musicId) is { } nested) return nested;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (FindMusic(item, musicId) is { } nested) return nested;
        }
        return null;
    }

    internal static DouyinParseResult ParseDetail(JsonElement root, string musicId)
    {
        var status = Number(root, "status_code");
        if (status != 0)
            throw new DouyinParseException(status is null ? "抖音原声详情缺少状态。" : $"抖音原声详情返回错误（{status}）。");
        var music = Property(root, "music_info");
        if (music.ValueKind != JsonValueKind.Object)
            throw new DouyinParseException("抖音未返回原声详情。");
        if (MusicId(music) != musicId)
            throw new DouyinParseException("抖音原声详情与链接 ID 不匹配。");
        return MapMusic(music, musicId);
    }

    private static DouyinParseResult MapMusic(JsonElement music, string musicId)
    {
        var duration = Number(music, "duration");
        var artists = ReadArtists(Property(music, "artists"));
        if (artists.Length == 0)
            artists = ReadArtists(Property(Property(music, "song"), "artists"));
        return new DouyinParseResult
        {
            AwemeId = musicId,
            SourceUrl = $"https://www.douyin.com/music/{musicId}",
            Title = Text(music, "title"),
            AuthorName = Text(music, "author") ?? Text(music, "owner_nickname"),
            AuthorAvatarUrl = ReadUrl(music, "avatar_medium", "avatar_thumb", "avatar_large"),
            CoverUrl = ReadUrl(music, "cover_large", "cover_medium", "cover_hd", "cover_thumb"),
            DurationMilliseconds = duration is > 0 and <= int.MaxValue ? duration.Value * 1000 : 0,
            MusicUrl = Flag(music, "is_restricted") || Flag(music, "prevent_download")
                ? null : ReadUrl(music, "play_url"),
            StandaloneMusic = new DouyinStandaloneMusic(
                Flag(music, "is_original_sound"),
                Text(music, "album"), artists,
                Number(music, "user_count"), Number(music, "music_collect_count"), Number(music, "material_use_count")),
        };
    }

    private static string[] ReadArtists(JsonElement artists) =>
        artists.ValueKind == JsonValueKind.Array
            ? artists.EnumerateArray().Select(artist => Text(artist, "name") ?? Text(artist, "nickname"))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray()
            : [];

    private static string? ReadUrl(JsonElement parent, params string[] fields)
    {
        foreach (var field in fields)
        {
            var urls = Property(Property(parent, field), "url_list");
            if (urls.ValueKind != JsonValueKind.Array) continue;
            foreach (var value in urls.EnumerateArray())
            {
                if (value.ValueKind == JsonValueKind.String
                    && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var url)
                    && url.Scheme is "http" or "https" && url.UserInfo.Length == 0)
                    return url.AbsoluteUri;
            }
        }
        return null;
    }

    private static JsonElement Property(JsonElement parent, string field) =>
        TryGetProperty(parent, field, out var value) ? value : default;

    private static bool Flag(JsonElement parent, string field) => Property(parent, field).ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement parent, string field) =>
        Property(parent, field) is { ValueKind: JsonValueKind.String } value
        && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;

    private static string? Id(JsonElement parent, string field) =>
        Property(parent, field) is { ValueKind: JsonValueKind.Number } value
            ? value.GetRawText() : Text(parent, field);

    private static string? MusicId(JsonElement music) => Id(music, "id_str") ?? Id(music, "mid") ?? Id(music, "id");

    private static long? Number(JsonElement parent, string field)
    {
        var value = Property(parent, field);
        return (value.ValueKind == JsonValueKind.Number
                ? value.TryGetInt64(out var count)
                : long.TryParse(Text(parent, field), NumberStyles.None, CultureInfo.InvariantCulture, out count))
            && count >= 0 ? count : null;
    }

    [GeneratedRegex("""<script\b[^>]*\bid\s*=\s*["'](?:RENDER_DATA|__UNIVERSAL_DATA_FOR_REHYDRATION__)["'][^>]*>(?<json>.*?)</script\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SsrScript();

    [GeneratedRegex("""(?:window\.)?\b(?:_ROUTER_DATA|_SSR_DATA|__INIT_PROPS__)\s*=\s*(?<json>[\[{].*?)</script\s*>""",
        RegexOptions.Singleline)]
    private static partial Regex SsrAssignment();
}
