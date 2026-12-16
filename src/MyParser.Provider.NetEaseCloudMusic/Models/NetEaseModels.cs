namespace MyParser.Provider.NetEaseCloudMusic.Models;

public sealed record NetEaseSearchSong(
    long Id,
    string Name,
    string Artists,
    string Album,
    string? CoverUrl)
{
    public long? DurationMs { get; init; }
}

public sealed record NetEaseAlbumSong(
    long Id,
    string Name,
    string Artists,
    long? DurationMs,
    string? CoverUrl,
    int? TrackNumber,
    string? Disc);

public sealed record NetEaseAlbumResult
{
    public required long AlbumId { get; init; }
    public required string Title { get; init; }
    public required string Artists { get; init; }
    public string? CoverUrl { get; init; }
    public required string SourceUrl { get; init; }
    public string? Description { get; init; }
    public long? PublishTime { get; init; }
    public string? Company { get; init; }
    public string? Type { get; init; }
    public string? SubType { get; init; }
    public required IReadOnlyList<NetEaseAlbumSong> Songs { get; init; }
}

public sealed record NetEaseParseResult
{
    public required long SongId { get; init; }
    public required string Title { get; init; }
    public required string Artists { get; init; }
    public required string Album { get; init; }
    public string? CoverUrl { get; init; }
    public string? SourceUrl { get; init; }
    public required string AudioUrl { get; init; }
    public long? DurationMs { get; init; }
    public string Quality { get; init; } = "standard";
    public string? FileType { get; init; }
    public long? FileSize { get; init; }
    public int? Bitrate { get; init; }
    public string? Lyric { get; init; }
    public string? TranslatedLyric { get; init; }
}
