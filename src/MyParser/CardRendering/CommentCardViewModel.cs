using System.Globalization;
using System.Reflection;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Media.Imaging;

namespace Shirobot.Plugin.MyParser.CardRendering;

/// <summary>
/// B 站 / 抖音共用的评论区卡片。与 <see cref="MediaCardViewModel"/> 同一视觉语言：
/// 封面模糊氛围底 + 平台双色调，评论落在一块毛玻璃面板上。
/// </summary>
public sealed class CommentCardViewModel
{
    public MediaCardPlatform Platform { get; init; } = MediaCardPlatform.Bilibili;
    public string PlatformName => Platform.Name;
    public bool IsBilibili => Platform.IsBilibili;
    public bool IsDouyin => Platform.IsDouyin;
    public IBrush AccentGradient => Platform.CreateGradient(1, 1);
    public IBrush AccentSoftGradient => Platform.CreateGradient(0.13, 0.13);
    public IBrush AccentTintGradient => Platform.CreateGradient(0.10, 0.06);
    public IBrush PrimaryBrush => new SolidColorBrush(Platform.Primary);

    /// <summary>作品封面：用作氛围底和标题旁的缩略图。</summary>
    public Bitmap? Cover { get; init; }
    public bool HasCover => Cover is not null;
    public bool HasNoCover => Cover is null;

    public string SourceTitle { get; init; } = "作品标题";
    /// <summary>底部说明，例如 "共 1.2万 条评论"。</summary>
    public string SourceMeta { get; init; } = string.Empty;
    public bool HasSourceMeta => !string.IsNullOrWhiteSpace(SourceMeta);
    /// <summary>当前评论页码（从 1 开始）。只有一页时不显示；还有下一页或已经翻过页时显示「第 N 页」。</summary>
    public int PageNumber { get; init; } = 1;
    public bool ShowPageNumber => PageNumber > 1 || HasMoreComments;
    public string PageText => $"第 {PageNumber} 页";
    /// <summary>顶部提示条：有操作提示或需要显示页码时出现。</summary>
    public bool HasHeaderBadge => HasActionHint || ShowPageNumber;
    /// <summary>提示条左侧的评论图标：显示页码时由页码胶囊打头，不再叠一个图标。</summary>
    public bool ShowHintIcon => HasActionHint && !ShowPageNumber;
    public string FooterText => HasSourceMeta ? $"{PlatformName} · {SourceMeta}" : PlatformName;
    /// <summary>右上角胶囊，例如 "热评 10"。</summary>
    public string CountText { get; init; } = string.Empty;
    public bool HasCountText => !string.IsNullOrWhiteSpace(CountText);
    /// <summary>评论里有图片时，底部提示「回复 原图 获取评论图片」。</summary>
    public bool HasImageHint => Comments.Any(comment => comment.HasAnyImage);
    public bool HasGif { get; init; }
    public bool HasMoreComments { get; init; }
    public bool HasActionHint => HasImageHint || HasGif || HasMoreComments;
    public string ActionHintText
    {
        get
        {
            var actions = new List<string>(2);
            if (HasMoreComments) actions.Add("回复「下一页」或「全部」");
            if (HasImageHint || HasGif) actions.Add("回复图片编号(如 #1) 取原图/GIF");
            // 每条操作独占一行，避免挤在一行时从「取原图」中间断开。
            return string.Join("\n", actions);
        }
    }

    /// <summary>点赞图标：B 站用竖拇指，抖音用爱心。</summary>
    public string LikeIcon => Platform.IsDouyin ? MediaCardIcons.Heart : MediaCardIcons.ThumbUp;
    public string PlatformIcon => Platform.IsDouyin ? MediaCardIcons.DouyinNote : MediaCardIcons.BilibiliTv;

    public IReadOnlyList<CommentCardItem> Comments { get; init; } = [];



    /// <summary>"3 分钟前" / "5 天前" / "11-02" / "2025-11-02"。</summary>
    public static string FormatRelativeTime(DateTimeOffset timestamp, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.Now;
        var elapsed = current - timestamp;
        if (elapsed < TimeSpan.FromMinutes(1)) return "刚刚";
        if (elapsed < TimeSpan.FromHours(1)) return $"{Math.Max(1, (int)elapsed.TotalMinutes)} 分钟前";
        if (elapsed < TimeSpan.FromDays(1)) return $"{Math.Max(1, (int)elapsed.TotalHours)} 小时前";
        if (elapsed < TimeSpan.FromDays(7)) return $"{Math.Max(1, (int)elapsed.TotalDays)} 天前";
        var local = timestamp.ToOffset(current.Offset);
        return local.Year == current.Year
            ? local.ToString("MM-dd", CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>去掉 "IP属地：" 前缀，只留地名。</summary>
    public static string NormalizeLocation(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return string.Empty;
        var value = location.Trim();
        if (value.StartsWith("IP属地", StringComparison.Ordinal)) value = value[4..];
        return value.TrimStart('：', ':', ' ');
    }
}

public sealed class CommentReplyLine
{
    public string UserName { get; init; } = "未知用户";
    public string Text { get; init; } = string.Empty;
    public bool IsAuthor { get; init; }
    public Bitmap? Image { get; init; }
    public bool HasImage => Image is not null;
    public bool IsGif { get; set; }
    /// <summary>取图编号（见 <see cref="CommentImageNumbering"/>），回复该数字取这张图。</summary>
    public int ImageNumber { get; init; }
    public string ImageTag => ImageNumber > 0 ? $"#{ImageNumber}" : string.Empty;
    /// <summary>图片左上角角标：编号与 GIF 合在一起，例如 "#3｜GIF"。</summary>
    public string ImageBadge => CommentImageBadge.Format(ImageNumber, IsGif);
    public bool HasImageBadge => HasImage && ImageBadge.Length > 0;
}

public sealed class CommentCardItem
{
    public int Floor { get; init; }
    /// <summary>评论图片的取图编号（见 <see cref="CommentImageNumbering"/>），标在图片左上角，回复该数字取这张图。</summary>
    public int ImageNumber { get; init; }
    public string ImageTag => ImageNumber > 0 ? $"#{ImageNumber}" : string.Empty;
    /// <summary>图片左上角角标：编号与 GIF 合在一起，例如 "#3｜GIF"。</summary>
    public string ImageBadge => CommentImageBadge.Format(ImageNumber, IsGif);
    public bool HasImageBadge => HasImage && ImageBadge.Length > 0;
    public bool HasAnyImage => HasImage || IsGif || ReplyPreviews.Any(reply => reply.HasImage);
    public Bitmap? Avatar { get; init; }
    public bool HasAvatar => Avatar is not null;
    public string UserName { get; init; } = "未知用户";
    public bool IsAuthor { get; init; }
    /// <summary>时间 · IP 属地。</summary>
    public string Meta { get; init; } = string.Empty;
    public bool HasMeta => !string.IsNullOrWhiteSpace(Meta);
    public string Message { get; init; } = string.Empty;
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);

    public Bitmap? Image { get; init; }
    public bool HasImage => Image is not null;
    public bool IsGif { get; set; }

    public string LikeText { get; init; } = "0";
    public bool HasLikes => LikeText is not ("" or "0");
    public string ReplyText { get; init; } = string.Empty;
    public bool HasReplies => !string.IsNullOrWhiteSpace(ReplyText);

    /// <summary>楼中楼回复预览；有预览时回复总数改写在预览框底部，不再单独显示胶囊。</summary>
    public IReadOnlyList<CommentReplyLine> ReplyPreviews { get; init; } = [];
    public bool HasReplyPreviews => ReplyPreviews.Count > 0;
    public bool ShowReplyPill => HasReplies && !HasReplyPreviews;
    public string ReplyTotalText => HasReplies ? $"共 {ReplyText}" : string.Empty;

    /// <summary>第一条不画分隔线。</summary>
    public bool ShowDivider { get; init; } = true;
}

/// <summary>
/// 作者标记配色：平台主色按明暗主题调和，避免浅色模式下高饱和平台色（B 站粉、抖音青）刺眼。
/// values = [ThemeVariant, MediaCardPlatform]；parameter = text（文字）/ tag（标签底）/ ring（头像外圈）。
/// </summary>
public sealed class AuthorAccentConverter : IMultiValueConverter
{
    public static readonly AuthorAccentConverter Instance = new();

    private static readonly Color LightInk = Color.Parse("#2A2D35");

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var dark = values.Count > 0 && values[0] is ThemeVariant variant && variant == ThemeVariant.Dark;
        var primary = (values.Count > 1 ? values[1] as MediaCardPlatform : null)?.Primary ?? Colors.Gray;
        var color = (parameter as string) switch
        {
            // 文字：浅色压暗 45%，深色提亮 25%
            "text" => dark ? Mix(primary, Colors.White, 0.25) : Mix(primary, LightInk, 0.45),
            // 标签底：淡淡一层平台色
            "tag" => WithAlpha(primary, dark ? 0.22 : 0.13),
            // 头像外圈：单色半透明，不用双色渐变
            "ring" => WithAlpha(dark ? primary : Mix(primary, LightInk, 0.15), dark ? 0.6 : 0.5),
            _ => primary,
        };
        return new SolidColorBrush(color);
    }

    private static Color Mix(Color a, Color b, double amount) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * amount),
        (byte)Math.Round(a.G + (b.G - a.G) * amount),
        (byte)Math.Round(a.B + (b.B - a.B) * amount));

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Round(255 * alpha), color.R, color.G, color.B);
}

internal static class CommentImageBadge
{
    public static string Format(int imageNumber, bool isGif) => (imageNumber > 0, isGif) switch
    {
        (true, true) => $"#{imageNumber}｜GIF",
        (true, false) => $"#{imageNumber}",
        (false, true) => "GIF",
        _ => string.Empty,
    };
}
