using System.Text;
using System.Text.Json;
using MyParser.Provider.Douyin.Infrastructure;
using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Parsing;
using static MyParser.Provider.Douyin.Parsing.DouyinParseHelpers;
using static MyParser.Provider.Douyin.Parsing.DouyinUrlParser;

namespace MyParser.Provider.Douyin.Services;

internal static class DouyinLiveService
{
    public static async Task<DouyinParseResult> FetchAsync(HttpClient http, DouyinLiveLink link, CancellationToken token)
    {
        if (!link.IsWebRoom) return await FetchShareAsync(http, link.Id, token);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://live.douyin.com/{link.Id}");
        request.Headers.TryAddWithoutValidation("User-Agent", DouyinConstants.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "text/html");
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var page = ParsePage(await response.Content.ReadAsByteArrayAsync(token), link.Id);
        // 网页有备用播放节点，但可能缺少开播时间和下播后的封面。
        var room = page.LiveRoom!;
        if (page.CoverUrl is not null && (!room.IsLive || page.CreateTimeUnixSeconds > 0 && room.Streams.Count > 0))
            return page;
        try
        {
            var detail = await FetchShareAsync(http, page.AwemeId, token);
            if (detail.LiveRoom!.WebRid is { } rid && rid != link.Id) return page;
            return page with
            {
                CoverUrl = page.CoverUrl ?? detail.CoverUrl,
                AuthorName = page.AuthorName ?? detail.AuthorName,
                AuthorAvatarUrl = page.AuthorAvatarUrl ?? detail.AuthorAvatarUrl,
                AuthorFollowerCount = Math.Max(page.AuthorFollowerCount, detail.AuthorFollowerCount),
                CreateTimeUnixSeconds = detail.CreateTimeUnixSeconds > 0 ? detail.CreateTimeUnixSeconds : page.CreateTimeUnixSeconds,
                LiveRoom = room with
                {
                    AudienceCount = room.AudienceCount ?? detail.LiveRoom.AudienceCount,
                    Streams = room.IsLive && room.Streams.Count == 0 ? detail.LiveRoom.Streams : room.Streams,
                },
            };
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException
                                     or DouyinParseException or JsonException or TaskCanceledException)
        {
            DiagnosticLog.Warning($"MyParser 抖音直播详情补全失败，使用网页信息: web_rid={link.Id}, error={ex.GetType().Name}");
            return page;
        }
    }

    private static async Task<DouyinParseResult> FetchShareAsync(HttpClient http, string roomId, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://webcast.amemv.com/webcast/room/reflow/info/?type_id=0&live_id=1&room_id={roomId}&app_id=1128");
        DouyinRequestHeaders.ApplySharePageHeaders(request);
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = document.RootElement;
        if (GetLong(root, "status_code") != 0 || !TryGetProperty(root, "data", out var data)
            || !TryGetProperty(data, "room", out var room) || RoomId(room) != roomId)
            throw new DouyinContentUnavailableException("未取得对应的抖音直播间信息。");
        return ParseRoom(room, data);
    }

    private static DouyinParseResult ParsePage(ReadOnlySpan<byte> scripts, string webRid)
    {
        // 抖音把页面状态拆成多个 JSON 字符串，前面的全局 roomInfo 可能为空。
        ReadOnlySpan<byte> marker = "__pace_f.push("u8;
        var payload = new StringBuilder();
        int start;
        while ((start = scripts.IndexOf(marker)) >= 0)
        {
            scripts = scripts[(start + marker.Length)..];
            try
            {
                var reader = new Utf8JsonReader(scripts);
                if (reader.Read() && reader.TokenType == JsonTokenType.StartArray
                    && reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var type) && type == 1
                    && reader.Read() && reader.TokenType == JsonTokenType.String)
                    payload.Append(reader.GetString());
            }
            catch (JsonException) { /* 非状态脚本 */ }
        }

        ReadOnlySpan<byte> key = "\"roomInfo\":"u8;
        ReadOnlySpan<byte> state = Encoding.UTF8.GetBytes(payload.ToString());
        while ((start = state.IndexOf(key)) >= 0)
        {
            state = state[(start + key.Length)..];
            try
            {
                var reader = new Utf8JsonReader(state);
                using var document = JsonDocument.ParseValue(ref reader);
                var info = document.RootElement;
                if (GetString(info, "web_rid") == webRid && TryGetProperty(info, "room", out var room)
                    && IsRoomNumber(RoomId(room))) return ParseRoom(room, info);
            }
            catch (JsonException) { /* 继续寻找完整的房间数据 */ }
        }
        throw new DouyinContentUnavailableException("抖音网页未返回对应的直播间信息。");
    }

    internal static string? RoomId(JsonElement room) => GetString(room, "id_str")
        ?? (TryGetProperty(room, "id", out var id) ? id.ToString() : null);

    internal static DouyinParseResult ParseRoom(JsonElement room, JsonElement info)
    {
        var roomId = RoomId(room);
        var status = GetFirstLong(room, "status", "status_str");
        if (!IsRoomNumber(roomId) || status == 0)
            throw new DouyinParseException("抖音直播间缺少房间号或直播状态。");
        if (!TryGetProperty(info, "anchor", out var anchor) && !TryGetProperty(room, "owner", out anchor))
            TryGetProperty(info, "author", out anchor);
        TryGetProperty(anchor, "follow_info", out var follow);
        var webRid = GetString(info, "web_rid") ?? GetString(anchor, "web_rid") ?? GetString(room, "web_rid");
        if (!IsRoomNumber(webRid)) webRid = null;
        var live = status == 2;
        TryGetProperty(room, "stats", out var stats);
        TryGetProperty(room, "game_data", out var game);
        TryGetProperty(game, "game_tag_info", out var tag);
        var gameName = GetString(tag, "game_tag_name");
        var audience = GetString(room, "user_count_str") ?? GetString(stats, "user_count_str")
            ?? (TryGetProperty(room, "user_count", out var count) ? count.ToString() : null);
        return new DouyinParseResult
        {
            AwemeId = roomId!,
            SourceUrl = webRid is null ? $"https://webcast.amemv.com/douyin/webcast/reflow/{roomId}"
                : $"https://live.douyin.com/{webRid}",
            Title = GetString(room, "title") ?? GetString(info, "desc") ?? "抖音直播",
            AuthorName = GetString(anchor, "nickname"),
            AuthorId = GetString(anchor, "sec_uid") ?? GetString(anchor, "id_str"),
            AuthorAvatarUrl = ExtractAuthorAvatarUrl(anchor),
            AuthorFollowerCount = GetLong(follow, "follower_count"),
            CoverUrl = ExtractFirstUrl(room, "cover") ?? GetString(room, "cover")
                ?? ExtractFirstUrl(room, "cover_url") ?? GetString(room, "cover_url")
                ?? ExtractFirstUrl(room, "room_cover") ?? ExtractFirstUrl(room, "background"),
            CreateTimeUnixSeconds = GetFirstLong(room, "start_time", "create_time"),
            Tags = string.IsNullOrWhiteSpace(gameName) ? [] : [gameName],
            LiveRoom = new DouyinLiveRoom(webRid, live, audience, live ? ReadStreams(room, info) : []),
        };
    }

    private static List<DouyinLiveStream> ReadStreams(JsonElement room, JsonElement info)
    {
        var streams = new List<DouyinLiveStream>();
        var urls = new HashSet<string>(StringComparer.Ordinal);
        if (TryGetProperty(room, "stream_url", out var app)) AddStreams(app);
        if (TryGetProperty(info, "web_stream_url", out var web)) AddStreams(web);
        return streams;

        void AddStreams(JsonElement stream)
        {
            if (TryGetProperty(stream, "hls_pull_url_map", out var map) && map.ValueKind == JsonValueKind.Object)
                foreach (var entry in map.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.String)
                        Add(entry.Value.GetString(), entry.Name switch
                        {
                            "FULL_HD1" => 1080, "HD1" => 720, "SD2" => 540, "SD1" => 360, _ => 0,
                        });
            Add(GetString(stream, "hls_pull_url"), 0);
        }

        void Add(string? value, int quality)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !SafeHttpTransport.IsAllowedUri(uri)
                || !uri.IsDefaultPort || !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) return;
            var url = uri.Scheme == "http" ? new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri : uri.AbsoluteUri;
            if (urls.Add(url)) streams.Add(new DouyinLiveStream(url, quality));
        }
    }
}
