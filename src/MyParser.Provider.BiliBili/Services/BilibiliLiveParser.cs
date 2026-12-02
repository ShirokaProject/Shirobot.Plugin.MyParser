using System.Net;
using System.Globalization;
using System.Text.Json;
using MyParser.Provider.BiliBili.Infrastructure;
using MyParser.Provider.BiliBili.Models;
using MyParser.Provider.BiliBili.Parsing;
using ShiroBot.SDK.Abstractions;

namespace MyParser.Provider.BiliBili.Services;

public sealed class BilibiliLiveParser(HttpClient http, PluginConfig? config = null)
{
    private const string RoomInitApi = "https://api.live.bilibili.com/room/v1/Room/room_init";
    private const string RoomInfoApi = "https://api.live.bilibili.com/room/v1/Room/get_info";
    private const string AnchorInfoApi = "https://api.live.bilibili.com/live_user/v1/UserInfo/get_anchor_in_room";
    private const string RoomPlayInfoApi = "https://api.live.bilibili.com/xlive/web-room/v2/index/getRoomPlayInfo";
    private const string AudienceApi = "https://api.live.bilibili.com/xlive/general-interface/v1/rank/getOnlineGoldRank";
    private const string GuardApi = "https://api.live.bilibili.com/xlive/app-room/v2/guardTab/topList";

    public async Task<BilibiliLiveParseResult> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        var roomId = BilibiliUrlParser.ExtractLiveRoomId(text);
        if (string.IsNullOrWhiteSpace(roomId))
        {
            throw new BilibiliParseException("无法从输入中提取 Bilibili 直播间号。");
        }

        using var roomJson = await GetJsonDocumentAsync(RoomInitApi, new Dictionary<string, string> { ["id"] = roomId }, $"https://live.bilibili.com/{roomId}", cancellationToken);
        var roomData = roomJson.RootElement.GetPropertyOrDefault("data") ?? throw new BilibiliParseException("B站直播 room_init 接口未返回 data。");
        var realRoomId = roomData.GetInt64OrDefault("room_id").ToString();
        if (string.IsNullOrWhiteSpace(realRoomId) || realRoomId == "0")
        {
            realRoomId = roomId;
        }

        var liveStatus = roomData.GetInt32OrDefault("live_status");
        var anchorUid = roomData.GetInt64OrDefault("uid");
        var referer = $"https://live.bilibili.com/{realRoomId}";
        using var infoJson = await GetJsonDocumentAsync(RoomInfoApi, new Dictionary<string, string> { ["room_id"] = realRoomId }, referer, cancellationToken);
        var infoRoom = infoJson.RootElement.GetPropertyOrDefault("data") ?? throw new BilibiliParseException("B站直播 get_info 接口未返回 data。");
        using var anchorJson = await GetJsonDocumentAsync(AnchorInfoApi, new Dictionary<string, string> { ["roomid"] = realRoomId }, referer, cancellationToken);
        var anchorInfo = anchorJson.RootElement.GetPropertyOrDefault("data")?.GetPropertyOrDefault("info");

        using var playJson = await GetJsonDocumentAsync(RoomPlayInfoApi, new Dictionary<string, string>
        {
            ["room_id"] = realRoomId,
            ["no_playurl"] = "0",
            ["mask"] = "1",
            ["qn"] = "10000",
            ["platform"] = "web",
            ["protocol"] = "0,1",
            ["format"] = "0,1,2",
            ["codec"] = "0,1,2",
            ["dolby"] = "5",
            ["panorama"] = "1",
        }, referer, cancellationToken);

        var data = playJson.RootElement.GetPropertyOrDefault("data") ?? throw new BilibiliParseException("B站直播播放接口未返回 data。");
        var streams = ParseStreams(data);
        if (config?.BilibiliBlockPcdn ?? true)
        {
            streams = streams.OrderBy(stream => BilibiliCdnPolicy.IsPcdnUrl(stream.Url)).ToList();
        }
        if (anchorUid <= 0) anchorUid = infoRoom.GetInt64OrDefault("uid");
        var pendant = GetAnchorPendantAsync(anchorUid, realRoomId, cancellationToken);
        var audience = liveStatus == 1 ? GetCountAsync(AudienceApi, "房间观众", "roomId", "pageSize", "onlineNum",
            anchorUid, realRoomId, cancellationToken) : Task.FromResult<long?>(null);
        var guards = GetCountAsync(GuardApi, "大航海", "roomid", "page_size", "num",
            anchorUid, realRoomId, cancellationToken);
        await Task.WhenAll((Task)pendant, audience, guards).ConfigureAwait(false);
        return BuildResult(roomId, realRoomId, liveStatus, roomData, infoRoom, anchorInfo,
            await pendant, await audience, await guards, streams);
    }

    private static BilibiliLiveParseResult BuildResult(string roomId, string realRoomId, int liveStatus,
        JsonElement roomData, JsonElement infoRoom, JsonElement? anchorInfo, string? pendant,
        long? audienceCount, long? guardCount, List<BilibiliLiveStream> streams)
    {
        var liveStartTs = roomData.GetInt64OrDefault("live_time");
        var liveStartTime = liveStartTs > 0 ? DateTimeOffset.FromUnixTimeSeconds(liveStartTs).ToLocalTime() : (DateTimeOffset?)null;
        var now = DateTimeOffset.Now;

        return new BilibiliLiveParseResult
        {
            RoomId = roomId,
            RealRoomId = realRoomId,
            SourceUrl = $"https://live.bilibili.com/{realRoomId}",
            LiveStatus = liveStatus,
            Title = infoRoom.GetStringOrDefault("title"),
            AnchorName = anchorInfo?.GetStringOrDefault("uname"),
            AnchorPendantUrl = pendant,
            AnchorAvatarUrl = anchorInfo?.GetStringOrDefault("face"),
            CoverUrl = FirstNonEmpty(infoRoom.GetStringOrDefault("user_cover"), infoRoom.GetStringOrDefault("keyframe")),
            AreaName = infoRoom.GetStringOrDefault("area_name"),
            ParentAreaName = infoRoom.GetStringOrDefault("parent_area_name"),
            Tags = (infoRoom.GetStringOrDefault("tags") ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct().Take(6).ToArray(),
            RoomAudienceCount = audienceCount,
            GuardCount = guardCount,
            LiveStartTime = liveStartTime,
            LiveDuration = liveStartTime is not null && liveStatus == 1 && now > liveStartTime.Value ? now - liveStartTime.Value : null,
            Streams = streams,
        };
    }

    private async Task<long?> GetCountAsync(string endpoint, string label, string roomKey, string pageSizeKey,
        string countKey, long uid, string roomId, CancellationToken cancellationToken)
    {
        if (uid <= 0) return null;
        try
        {
            using var json = await GetJsonDocumentAsync(endpoint, new Dictionary<string, string>
            {
                ["ruid"] = uid.ToString(CultureInfo.InvariantCulture),
                [roomKey] = roomId,
                ["page"] = "1",
                [pageSizeKey] = "1",
            }, $"https://live.bilibili.com/{roomId}", cancellationToken).ConfigureAwait(false);
            var data = json.RootElement.GetPropertyOrDefault("data");
            if (endpoint == GuardApi) data = data?.GetPropertyOrDefault("info");
            return data?.GetPropertyOrDefault(countKey) is { } count
                && long.TryParse(count.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                && value >= 0 ? value : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser Bilibili {label}获取失败: room_id={roomId}, {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static List<BilibiliLiveStream> ParseStreams(JsonElement data)
    {
        var result = new List<BilibiliLiveStream>();
        var playurl = data.GetPropertyOrDefault("playurl_info")?.GetPropertyOrDefault("playurl");
        var streamArray = playurl?.GetPropertyOrDefault("stream").EnumerateArrayOrEmpty() ?? [];
        foreach (var stream in streamArray)
        {
            var protocol = stream.GetStringOrDefault("protocol_name") ?? string.Empty;
            foreach (var format in stream.GetPropertyOrDefault("format").EnumerateArrayOrEmpty())
            {
                var formatName = format.GetStringOrDefault("format_name") ?? string.Empty;
                foreach (var codec in format.GetPropertyOrDefault("codec").EnumerateArrayOrEmpty())
                {
                    var codecName = codec.GetStringOrDefault("codec_name") ?? string.Empty;
                    var currentQn = codec.GetInt32OrDefault("current_qn");
                    var acceptQn = GetInt32ArrayOrEmpty(codec, "accept_qn");
                    var baseUrl = codec.GetStringOrDefault("base_url") ?? string.Empty;
                    var cdnIndex = 0;
                    foreach (var urlInfo in codec.GetPropertyOrDefault("url_info").EnumerateArrayOrEmpty())
                    {
                        cdnIndex++;
                        var url = (urlInfo.GetStringOrDefault("host") ?? string.Empty) + baseUrl + (urlInfo.GetStringOrDefault("extra") ?? string.Empty);
                        if (string.IsNullOrWhiteSpace(url))
                        {
                            continue;
                        }

                        result.Add(new BilibiliLiveStream
                        {
                            Protocol = protocol,
                            Format = formatName,
                            Codec = codecName,
                            CurrentQn = currentQn,
                            AcceptQn = acceptQn,
                            CdnIndex = cdnIndex,
                            Url = url,
                        });
                    }
                }
            }
        }

        return result.OrderBy(StreamRank).ThenByDescending(i => i.CurrentQn).ThenBy(i => i.CdnIndex).ToList();
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i));
    }

    private static List<int> GetInt32ArrayOrEmpty(JsonElement element, string name)
    {
        var value = element.GetPropertyOrDefault(name);
        if (value is not { ValueKind: JsonValueKind.Array })
        {
            return [];
        }

        var result = new List<int>();
        foreach (var item in value.Value.EnumerateArray())
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.Number when item.TryGetInt32(out var n):
                    result.Add(n);
                    break;
                case JsonValueKind.String when int.TryParse(item.GetString(), out var n):
                    result.Add(n);
                    break;
            }
        }

        return result;
    }

    private static int StreamRank(BilibiliLiveStream stream)
    {
        return (stream.Protocol, stream.Format, stream.Codec) switch
        {
            ("http_hls", "fmp4", "avc") => 0,
            ("http_hls", "ts", "avc") => 1,
            ("http_stream", "flv", "avc") => 2,
            ("http_hls", "fmp4", "hevc") => 3,
            ("http_hls", "ts", "hevc") => 4,
            ("http_stream", "flv", "hevc") => 5,
            ("http_hls", "fmp4", "av1") => 6,
            _ => 99,
        };
    }

    /// <summary>主播头像框：用户名片接口的 pendant.image，取不到不影响解析。</summary>
    private async Task<string?> GetAnchorPendantAsync(long uid, string roomId, CancellationToken cancellationToken)
    {
        if (uid <= 0) return null;
        try
        {
            using var json = await GetJsonDocumentAsync(BilibiliConstants.UserCardApi, new Dictionary<string, string> { ["mid"] = uid.ToString() },
                $"https://live.bilibili.com/{roomId}", cancellationToken);
            var image = json.RootElement.GetPropertyOrDefault("data")?.GetPropertyOrDefault("card")?.GetPropertyOrDefault("pendant")?.GetStringOrDefault("image");
            return string.IsNullOrWhiteSpace(image) ? null : image;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser Bilibili 主播头像框加载失败: room_id={roomId}, {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private async Task<JsonDocument> GetJsonDocumentAsync(string url, Dictionary<string, string> parameters, string referer, CancellationToken cancellationToken)
    {
        var uri = url + "?" + string.Join("&", parameters.Select(i => $"{WebUtility.UrlEncode(i.Key)}={WebUtility.UrlEncode(i.Value)}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyHeaders(request, referer);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var code = json.RootElement.GetInt32OrDefault("code");
        if (code != 0)
        {
            throw new BilibiliParseException($"B站直播接口错误 {code}: {json.RootElement.GetStringOrDefault("message")}");
        }

        return JsonDocument.Parse(json.RootElement.GetRawText());
    }

    private void ApplyHeaders(HttpRequestMessage request, string referer)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", BilibiliConstants.UserAgent);
        request.Headers.TryAddWithoutValidation("Referer", referer);
        request.Headers.TryAddWithoutValidation("Origin", "https://live.bilibili.com");
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        if (!string.IsNullOrWhiteSpace(MyParserRuntime.BilibiliCookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", MyParserRuntime.BilibiliCookie);
        }
    }
}
