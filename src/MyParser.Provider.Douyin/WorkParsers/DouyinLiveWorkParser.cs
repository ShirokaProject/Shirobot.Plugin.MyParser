using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Services;
using System.Text.Json;
using MyParser.Provider.Douyin.Abstractions;
using static MyParser.Provider.Douyin.Parsing.DouyinParseHelpers;

namespace MyParser.Provider.Douyin.WorkParsers;

public sealed class DouyinLiveWorkParser : IDouyinWorkParser
{
    public bool CanParse(JsonElement aweme)
    {
        return FindRoom(aweme).ValueKind == JsonValueKind.Object;
    }

    public DouyinParseResult Parse(JsonElement aweme, string fallbackAwemeId, string sourceUrl)
    {
        return DouyinLiveService.ParseRoom(FindRoom(aweme), aweme);
    }

    private static JsonElement FindRoom(JsonElement aweme)
    {
        foreach (var property in new[] { "room", "live_room", "webcast_room" })
        {
            if (TryGetProperty(aweme, property, out var room) && room.ValueKind == JsonValueKind.Object
                && Parsing.DouyinUrlParser.IsRoomNumber(DouyinLiveService.RoomId(room))
                && GetFirstLong(room, "status", "status_str") > 0) return room;
        }

        return default;
    }
}
