using System.Globalization;
using Avalonia.Media.Imaging;

namespace MyParser.Provider.YouTube.Views;

/// <summary>YouTube 卡片上的一个 Material 3 assist chip：图标（Material Symbols 路径）+ 文字。</summary>
public sealed record YouTubeCardChip(string Icon, string Text);

public sealed class YouTubeCardViewModel
{
    // 实心时钟（access_time_filled），与实心的点赞、眼睛视觉重量一致。
    public const string ScheduleIcon = "M11.99 2C6.47 2 2 6.48 2 12s4.47 10 9.99 10C17.52 22 22 17.52 22 12S17.52 2 11.99 2zm3.3 14.71L11 12.41V7h2v4.59l3.71 3.71-1.42 1.41z";
    public const string ThumbUpIcon = "M1 21h4V9H1v12zm22-11c0-1.1-.9-2-2-2h-6.31l.95-4.57.03-.32c0-.41-.17-.79-.44-1.06L14.17 1 7.59 7.59C7.22 7.95 7 8.45 7 9v10c0 1.1.9 2 2 2h9c.83 0 1.54-.5 1.84-1.22l3.02-7.05c.09-.23.14-.47.14-.73v-2z";
    public const string VisibilityIcon = "M12 4.5C7 4.5 2.73 7.61 1 12c1.73 4.39 6 7.5 11 7.5s9.27-3.11 11-7.5c-1.73-4.39-6-7.5-11-7.5zM12 17c-2.76 0-5-2.24-5-5s2.24-5 5-5 5 2.24 5 5-2.24 5-5 5zm0-8c-1.66 0-3 1.34-3 3s1.34 3 3 3 3-1.34 3-3-1.34-3-3-3z";

    public YouTubeCardViewModel()
    {
        // 设计时数据
        Title = "Avalonia 12 发布会完整回放：新的文本排版引擎与无头渲染";
        ChannelName = "Avalonia UI";
        Chips = [new(ScheduleIcon, "1:12:30"), new(ThumbUpIcon, "8.6万"), new(VisibilityIcon, "120万")];
    }

    public Bitmap? Cover { get; init; }
    public bool HasCover => Cover is not null;
    public double CoverAspectRatio { get; init; } = 16d / 9;
    public double CoverHeight => 320 / CoverAspectRatio;
    public string Title { get; init; } = string.Empty;
    public string ChannelName { get; init; } = string.Empty;
    public bool HasChannel => !string.IsNullOrWhiteSpace(ChannelName);
    /// <summary>频道头像拿不到，用 Material 风格的首字母头像代替。</summary>
    public string ChannelInitial => HasChannel
        ? StringInfo.GetNextTextElement(ChannelName.Trim()).ToUpperInvariant()
        : string.Empty;
    public IReadOnlyList<YouTubeCardChip> Chips { get; init; } = [];
    public bool HasChips => Chips.Count > 0;

    /// <summary>中文计数：1.2万 / 3.4亿。</summary>
    public static string FormatCount(long count) => count switch
    {
        >= 100_000_000 => $"{count / 100_000_000d:0.#}亿",
        >= 10_000 => $"{count / 10_000d:0.#}万",
        _ => count.ToString("N0", CultureInfo.InvariantCulture),
    };

    public static string FormatDuration(long seconds)
    {
        if (seconds <= 0) return string.Empty;
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }
}
