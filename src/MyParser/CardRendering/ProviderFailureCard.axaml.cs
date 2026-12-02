using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;

namespace Shirobot.Plugin.MyParser.CardRendering;

public partial class ProviderFailureCard : UserControl
{
    public ProviderFailureCard() => AvaloniaXamlLoader.Load(this);

    public static Bitmap LoadIllustration(bool isDouyin, bool unavailable, bool loginRequired = false, bool isGeneric = false)
    {
        var resource = isGeneric ? "MyParser.ProviderFailure.png" : (isDouyin, unavailable, loginRequired) switch
        {
            (true, _, true) => "MyParser.Douyin.LoginRequired.png",
            (false, _, true) => "MyParser.Bilibili.LoginRequired.png",
            (true, true, _) => "MyParser.Douyin.ContentUnavailable.png",
            (true, false, _) => "MyParser.Douyin.FailureIllustration.png",
            (false, true, _) => "MyParser.Bilibili.VideoUnavailable.png",
            _ => "MyParser.Bilibili.FailureIllustration.png",
        };
        using var stream = typeof(ProviderFailureCard).Assembly
            .GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing failure illustration: {resource}");
        // The 170px illustration renders at 192 DPI (2x), so the assets are stored at 340px.
        return Bitmap.DecodeToWidth(stream, 340);
    }
}

public sealed record ProviderFailureCardViewModel(
    Bitmap Illustration, bool IsDouyin, string Category, string Title, string Description, string Hint,
    string? OtherProviderName = null)
{
    public bool IsBilibili => !IsDouyin && !IsGeneric;
    public bool IsGeneric => OtherProviderName is not null;
    public string Header => $"{OtherProviderName ?? (IsDouyin ? "抖音" : "Bilibili")} · 解析状态";
    public string? PlatformIcon => OtherProviderName switch
    {
        "网易云音乐" => FailurePlatformIcons.NetEase,
        "小黑盒" => FailurePlatformIcons.Heybox,
        "微信视频号" => FailurePlatformIcons.WeixinChannels,
        _ => IsBilibili ? MediaCardIcons.BilibiliTv : null,
    };
    public bool HasPlatformIcon => PlatformIcon is not null;
    public Avalonia.Media.IBrush? PlatformIconBrush => OtherProviderName switch
    {
        "网易云音乐" => Avalonia.Media.Brush.Parse("#E72B48"),
        "小黑盒" => Avalonia.Media.Brush.Parse("#7088A5"),
        "微信视频号" => Avalonia.Media.Brush.Parse("#D87518"),
        _ => null,
    };
}
