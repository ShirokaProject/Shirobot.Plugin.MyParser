using System.Text.Json;
using MyParser.Provider.NetEaseCloudMusic.Models;

namespace MyParser.Provider.NetEaseCloudMusic.Parsing;

public sealed partial class NetEaseParser
{
    public async Task<NetEaseAlbumResult> ParseAlbumAsync(string text, CancellationToken cancellationToken = default)
    {
        var albumId = NetEaseUrlParser.ExtractAlbumId(text)
                      ?? throw new NetEaseParseException("无法从输入中提取网易云专辑 ID。");
        var json = await _http.GetStringAsync($"https://music.163.com/api/v1/album/{albumId}",
            MyParserRuntime.NetEaseCloudMusicCookie, cancellationToken).ConfigureAwait(false);
        return ParseAlbumResponse(json, albumId);
    }

    internal static NetEaseAlbumResult ParseAlbumResponse(string json, long albumId)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (GetInt64(root, "code") != 200)
            throw new NetEaseParseException("专辑接口返回错误：" + GetInt64(root, "code"));
        if (!root.TryGetProperty("album", out var album) || album.ValueKind != JsonValueKind.Object
            || GetInt64(album, "id") != albumId)
            throw new NetEaseParseException("未找到对应的专辑信息。");
        if (!root.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array)
            throw new NetEaseParseException("专辑接口未返回曲目列表。");

        var artists = JoinNames(album, "artists");
        if (artists is null && album.TryGetProperty("artist", out var artist))
            artists = GetString(artist, "name");
        var cover = GetString(album, "picUrl");
        var tracks = new List<NetEaseAlbumSong>();
        var seen = new HashSet<long>();
        foreach (var song in songs.EnumerateArray())
        {
            var id = GetInt64(song, "id");
            if (id <= 0 || !seen.Add(id)) continue;
            var songAlbum = song.TryGetProperty("al", out var al) ? al
                : song.TryGetProperty("album", out var legacyAlbum) ? legacyAlbum : default;
            var trackNumber = GetInt64(song, "no");
            tracks.Add(new NetEaseAlbumSong(
                id, GetString(song, "name") ?? id.ToString(),
                JoinNames(song, "ar") ?? JoinNames(song, "artists") ?? artists ?? "未知歌手",
                GetNullableInt64(song, "dt") ?? GetNullableInt64(song, "duration"),
                GetString(songAlbum, "picUrl") ?? cover,
                trackNumber is > 0 and <= int.MaxValue ? (int)trackNumber : null,
                GetString(song, "cd")));
        }

        return new NetEaseAlbumResult
        {
            AlbumId = albumId,
            Title = GetString(album, "name") ?? albumId.ToString(),
            Artists = artists ?? "未知歌手",
            CoverUrl = cover,
            SourceUrl = NetEaseUrlParser.BuildAlbumUrl(albumId),
            Description = GetString(album, "description"),
            PublishTime = GetNullableInt64(album, "publishTime"),
            Company = GetString(album, "company"),
            Type = GetString(album, "type"),
            SubType = GetString(album, "subType"),
            Songs = tracks,
        };
    }
}
