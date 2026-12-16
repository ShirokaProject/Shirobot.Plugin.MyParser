using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using MyParser.Provider.NetEaseCloudMusic.Models;
using MyParser.Provider.NetEaseCloudMusic.Parsing;

namespace MyParser.Provider.NetEaseCloudMusic.Views;

public partial class NetEaseSearchCard : UserControl
{
    public const double RenderDpi = 144;

    public NetEaseSearchCard()
    {
        InitializeComponent();
    }
}

public sealed record NetEaseSearchCardViewModel(string? Keyword, IReadOnlyList<NetEaseSearchCardRow> Songs,
    NetEaseAlbumCardInfo? Album = null)
{
    public const string CommandUsage = "#wyy <歌名或歌手>";
    public const string Example = "#wyy 晴天";
    public const string ReplyHint = "引用结果卡并回复序号，即可发送歌曲。";

    public static NetEaseSearchCardViewModel Usage { get; } = new(null, []);

    public string? Notice { get; init; }

    public bool IsUsage => Keyword is null && Album is null && Notice is null;
    public bool IsAlbum => Album is not null;
    public bool HasSongs => Songs.Count > 0;
    public string Title => Album?.Title ?? (Notice is not null ? "搜索暂不可用" : IsUsage ? "搜一首歌" : "搜索结果");
    public string Subtitle => Album?.Subtitle ?? Notice ?? (IsUsage ? "搜索歌曲、歌手，选择想听的音乐。" : $"关键词：{Keyword}");
    public string CountText => $"{Songs.Count} 首";
    public string? Hint => this switch
    {
        { Notice: not null } => null,
        { IsAlbum: true, HasSongs: true } => "引用专辑卡并回复序号，即可发送歌曲。",
        { IsAlbum: true } => "专辑暂无曲目。",
        { IsUsage: true } or { HasSongs: true } => ReplyHint,
        _ => "未找到歌曲，试试换个歌名或歌手。",
    };

    public Bitmap? AlbumCover => Album?.Cover;
    public bool HasAlbumCover => AlbumCover is not null;
    public string? AlbumDescription => Album?.Description;
    public bool HasAlbumDescription => !string.IsNullOrWhiteSpace(AlbumDescription);

    public static NetEaseSearchCardViewModel ForNotice(string message) => new(null, []) { Notice = message };

    public static NetEaseSearchCardViewModel ForResults(string keyword, IReadOnlyList<NetEaseSearchSong> songs,
        IReadOnlyDictionary<string, Bitmap?>? covers = null) =>
        new(keyword, songs.Select((song, index) => new NetEaseSearchCardRow(
            index + 1, song.Name, song.Artists, song.Album,
            song.CoverUrl is { } url ? covers?.GetValueOrDefault(url) : null,
            Duration: NetEaseMusicCardViewModel.FormatDuration(song.DurationMs?.ToString(CultureInfo.InvariantCulture)))).ToArray());

    public static NetEaseSearchCardViewModel ForAlbum(ParsedMedia media, Bitmap? cover,
        IReadOnlyDictionary<string, Bitmap?>? trackCovers = null)
    {
        var date = long.TryParse(media.Attributes.GetValueOrDefault("publish_time"), out var publishTime)
                   && publishTime > 0 && publishTime <= DateTimeOffset.MaxValue.AddHours(-8).ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(publishTime).ToOffset(TimeSpan.FromHours(8))
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
        var artists = media.AuthorName ?? string.Empty;
        var subtitle = date is null ? artists : string.Join(" · ", new[] { artists, date }.Where(text => text.Length > 0));
        var tracks = NetEaseParseProvider.GetAlbumTracks(media).Select((song, index) => new NetEaseSearchCardRow(
            index + 1, song.Text ?? string.Empty, song.Caption ?? string.Empty, string.Empty,
            trackCovers?.GetValueOrDefault(song.Attributes.GetValueOrDefault("cover_url", string.Empty)) ?? cover,
            Duration: NetEaseMusicCardViewModel.FormatDuration(song.Attributes.GetValueOrDefault("duration_ms")))).ToArray();
        var description = media.Description is { } text
            ? string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            : null;
        return new(null, tracks, new NetEaseAlbumCardInfo(media.Title ?? "专辑", subtitle, description, cover));
    }
}

public sealed record NetEaseAlbumCardInfo(string Title, string Subtitle, string? Description, Bitmap? Cover)
{
    public const double CoverSize = 72;
}

public sealed record NetEaseSearchCardRow(int Number, string Name, string Artists, string Album, Bitmap? Cover,
    string Duration = "")
{
    public const double CoverSize = 32;

    public bool HasCover => Cover is not null;
    public bool HasDuration => Duration.Length > 0;
    public string Details => string.IsNullOrWhiteSpace(Album) ? Artists : $"{Artists} · {Album}";
}
