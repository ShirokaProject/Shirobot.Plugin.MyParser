using System.Globalization;
using Avalonia.Media.Imaging;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.Views;

/// <summary>兜底卡上的一个数据块：图标（24×24 网格路径）+ 数值。</summary>
internal sealed record GenericMediaCardChip(string Icon, string Text);

/// <summary>
/// 统一兜底卡：平台没有专属卡片，或专属卡片渲染失败时使用。
/// 只展示人能读懂的字段：原始属性只挑已知的计数 / 时长，内部字段（id、token、cursor 等）一律不上卡。
/// </summary>
internal sealed class GenericMediaCardViewModel
{
    public Bitmap? Cover { get; init; }
    public bool HasCover => Cover is not null;
    public double CoverHeight => HasCover ? 180 : 112;

    public string ProviderName { get; init; } = string.Empty;
    public string ProviderInitial => Initial(ProviderName);
    public string KindName { get; init; } = string.Empty;
    public string KindIcon { get; init; } = MediaCardIcons.File;

    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string TagsText { get; init; } = string.Empty;
    public bool HasTags => !string.IsNullOrWhiteSpace(TagsText);

    public string Author { get; init; } = string.Empty;
    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);
    public string AuthorInitial => Initial(Author);
    public string AuthorMeta { get; init; } = string.Empty;

    public IReadOnlyList<GenericMediaCardChip> Chips { get; init; } = [];
    public bool HasChips => Chips.Count > 0;

    public GenericMediaCardViewModel()
    {
        // 设计时数据
        ProviderName = "示例平台";
        KindName = "视频";
        KindIcon = MediaCardIcons.Play;
        Title = "没有专属卡片的平台会用这张兜底卡";
        Author = "某某作者";
        AuthorMeta = "示例平台 · 2026-11-25";
        Description = "展示标题、作者、简介与常见的计数信息。";
        Chips = [new(MediaCardIcons.Clock, "12:34"), new(MediaCardIcons.Play, "12万"), new(MediaCardIcons.ThumbUp, "8,640")];
    }

    public static GenericMediaCardViewModel Create(ParsedMedia media, Bitmap? cover)
    {
        var (kindName, kindIcon) = media.Kind switch
        {
            ParsedMediaKind.Video => ("视频", MediaCardIcons.Play),
            ParsedMediaKind.Gallery => ("图集", MediaCardIcons.Image),
            ParsedMediaKind.Article => ("文章", MediaCardIcons.File),
            ParsedMediaKind.Dynamic => ("动态", MediaCardIcons.File),
            ParsedMediaKind.Track => ("音频", MediaCardIcons.Music),
            ParsedMediaKind.Live => ("直播", MediaCardIcons.Waveform),
            ParsedMediaKind.Collection => ("合集", MediaCardIcons.Playlist),
            _ => ("内容", MediaCardIcons.File),
        };
        var publishDate = PublishDate(media.Attributes);
        return new GenericMediaCardViewModel
        {
            Cover = cover,
            ProviderName = media.ProviderName,
            KindName = kindName,
            KindIcon = kindIcon,
            Title = string.IsNullOrWhiteSpace(media.Title) ? $"{media.ProviderName} {kindName}" : media.Title.Trim(),
            Description = media.Description?.Trim() ?? string.Empty,
            TagsText = string.Join("  ", media.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)).Take(4).Select(tag => "#" + tag.Trim().TrimStart('#'))),
            Author = media.AuthorName?.Trim() ?? string.Empty,
            AuthorMeta = string.IsNullOrEmpty(publishDate) ? media.ProviderName : $"{publishDate} 发布",
            Chips = BuildChips(media.Attributes),
        };
    }

    private static IReadOnlyList<GenericMediaCardChip> BuildChips(IReadOnlyDictionary<string, string> attributes)
    {
        var chips = new List<GenericMediaCardChip>();
        if (Duration(attributes) is { } duration) chips.Add(new(MediaCardIcons.Clock, MediaCardViewModel.FormatDuration(duration)));
        foreach (var (icon, keys) in new (string, string[])[]
                 {
                     (MediaCardIcons.Play, ["views", "plays"]),
                     (MediaCardIcons.ThumbUp, ["likes"]),
                     (MediaCardIcons.Comment, ["comments", "replies"]),
                     (MediaCardIcons.Star, ["favorites", "collects"]),
                     (MediaCardIcons.Share, ["shares"]),
                 })
        {
            var value = keys.Select(key => attributes.GetValueOrDefault(key)).FirstOrDefault(v => long.TryParse(v, out var n) && n > 0);
            if (value is not null) chips.Add(new(icon, MediaCardViewModel.FormatCount(value)));
        }
        return chips;
    }

    private static TimeSpan? Duration(IReadOnlyDictionary<string, string> attributes)
    {
        if (long.TryParse(attributes.GetValueOrDefault("duration_seconds"), out var seconds) && seconds > 0) return TimeSpan.FromSeconds(seconds);
        if (long.TryParse(attributes.GetValueOrDefault("duration_ms"), out var ms) && ms >= 1000) return TimeSpan.FromMilliseconds(ms);
        return null;
    }

    private static string PublishDate(IReadOnlyDictionary<string, string> attributes)
    {
        if (DateTimeOffset.TryParse(attributes.GetValueOrDefault("publish_time"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (long.TryParse(attributes.GetValueOrDefault("create_time"), out var unix) && unix > 0)
            return DateTimeOffset.FromUnixTimeSeconds(unix).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return string.Empty;
    }

    private static string Initial(string text) => string.IsNullOrWhiteSpace(text)
        ? "?"
        : StringInfo.GetNextTextElement(text.Trim()).ToUpperInvariant();
}
