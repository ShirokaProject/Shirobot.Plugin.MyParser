using MyParser.Provider.NetEaseCloudMusic.Parsing;
using MyParser.Provider.NetEaseCloudMusic.Infrastructure;

namespace MyParser.Provider.NetEaseCloudMusic.Parsing;

public sealed class NetEaseParseProvider(NetEaseParser parser) : IParseProviderWithParser, IProviderPriority, IDisposable
{
    public NetEaseParser Parser { get; } = parser;
    public object ParserObject => Parser;
    public string Id => "neteasecloudmusic";
    public string Name => "网易云音乐";
    public int Priority => 30;

    public bool CanHandle(string text) => NetEaseUrlParser.ContainsNetEaseSongUrl(text)
                                          || NetEaseUrlParser.ExtractAlbumId(text) is not null;

    public async Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        var outcome = await ParseWithResultAsync(text, cancellationToken).ConfigureAwait(false);
        return outcome.Media ?? throw new NetEaseParseException(outcome.FailureReason ?? "网易云音乐解析失败。");
    }

    public async Task<ProviderParseResult> ParseWithResultAsync(string text, CancellationToken cancellationToken = default)
    {
        if (NetEaseUrlParser.ExtractAlbumId(text) is not null)
        {
            var album = await Parser.ParseAlbumAsync(text, cancellationToken).ConfigureAwait(false);
            return new ProviderParseResult(FromAlbum(album));
        }
        var (result, failureReason) = await Parser.ParseAsync(text, cancellationToken).ConfigureAwait(false);
        if (result is null) return new ProviderParseResult(null, failureReason);

        return new ProviderParseResult(new ParsedMedia
        {
            ProviderId = Id,
            ProviderName = Name,
            MediaId = result.SongId.ToString(),
            SourceUrl = result.SourceUrl,
            Title = result.Title,
            AuthorName = result.Artists,
            CoverUrl = result.CoverUrl,
            MusicUrl = result.AudioUrl,
            Tags = [result.Quality],
            Kind = ParsedMediaKind.Track,
            Assets =
            [
                new MediaAsset
                {
                    Kind = MediaAssetKind.Audio,
                    Url = result.AudioUrl,
                    Label = result.Quality,
                    CacheKey = $"neteasecloudmusic:{result.SongId}:{result.Quality}:{result.FileType}",
                    FileNamePrefix = $"{result.Title}_{result.Artists}",
                    FileExtension = result.FileType ?? "mp3",
                    RequestHeaders = new Dictionary<string, string> { ["User-Agent"] = NetEaseHttp.UserAgent, ["Referer"] = NetEaseHttp.Referer },
                },
            ],
            Description = $"{result.Album} · {result.Quality}",
            Attributes = new Dictionary<string, string>
            {
                ["album"] = result.Album, ["quality"] = result.Quality, ["file_type"] = result.FileType ?? "mp3",
                ["file_size"] = result.FileSize?.ToString() ?? string.Empty, ["bitrate"] = result.Bitrate?.ToString() ?? string.Empty,
                ["lyrics"] = result.Lyric ?? string.Empty, ["translated_lyrics"] = result.TranslatedLyric ?? string.Empty,
                ["duration_ms"] = result.DurationMs?.ToString() ?? string.Empty,
            },
        });
    }

    internal static IEnumerable<MediaContentBlock> GetAlbumTracks(ParsedMedia media) =>
        media.Content.Where(block => block.Attributes.GetValueOrDefault("category") == "song");

    internal ParsedMedia FromAlbum(MyParser.Provider.NetEaseCloudMusic.Models.NetEaseAlbumResult album) => new()
    {
        ProviderId = Id,
        ProviderName = Name,
        MediaId = $"album:{album.AlbumId}",
        Kind = ParsedMediaKind.Collection,
        SourceUrl = album.SourceUrl,
        Title = album.Title,
        AuthorName = album.Artists,
        CoverUrl = album.CoverUrl,
        Description = album.Description,
        Attributes = new Dictionary<string, string>
        {
            ["collection_type"] = "album",
            ["album_id"] = album.AlbumId.ToString(),
            ["song_count"] = album.Songs.Count.ToString(),
            ["publish_time"] = album.PublishTime?.ToString() ?? string.Empty,
            ["company"] = album.Company ?? string.Empty,
            ["album_type"] = album.Type ?? string.Empty,
            ["album_sub_type"] = album.SubType ?? string.Empty,
        },
        Content = album.Songs.Select(song => new MediaContentBlock
        {
            Kind = MediaContentKind.Text,
            Text = song.Name,
            Caption = song.Artists,
            Url = NetEaseUrlParser.BuildSongUrl(song.Id),
            Attributes = new Dictionary<string, string>
            {
                ["category"] = "song",
                ["song_id"] = song.Id.ToString(),
                ["duration_ms"] = song.DurationMs?.ToString() ?? string.Empty,
                ["cover_url"] = song.CoverUrl ?? string.Empty,
                ["track_number"] = song.TrackNumber?.ToString() ?? string.Empty,
                ["disc"] = song.Disc ?? string.Empty,
            },
        }).ToArray(),
    };

    public void Dispose() => Parser.Dispose();
}
