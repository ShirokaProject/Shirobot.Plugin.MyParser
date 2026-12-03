using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Shirobot.Plugin.MyParser.CardRendering;

/// <summary>
/// 圆形头像 / 图标：直接 DrawImage 再按圆裁剪，按 UniformToFill 居中取景。
/// 不用 Ellipse + ImageBrush：画刷会按排版尺寸先栅格化，渲染缩放（宿主按 DPI 放大）时小图会糊成马赛克。
/// </summary>
public sealed class CircleImage : Control
{
    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<CircleImage, IImage?>(nameof(Source));

    static CircleImage()
    {
        AffectsRender<CircleImage>(SourceProperty);
    }

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (Source is not { } source || bounds.Width <= 0 || bounds.Height <= 0) return;
        var size = source.Size;
        if (size.Width <= 0 || size.Height <= 0) return;

        // UniformToFill：按较大的缩放比铺满，再从源图中心裁出与目标同比例的区域。
        var scale = Math.Max(bounds.Width / size.Width, bounds.Height / size.Height);
        var sourceWidth = bounds.Width / scale;
        var sourceHeight = bounds.Height / scale;
        var sourceRect = new Rect((size.Width - sourceWidth) / 2, (size.Height - sourceHeight) / 2, sourceWidth, sourceHeight);

        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
        using (context.PushGeometryClip(new EllipseGeometry(bounds)))
            context.DrawImage(source, sourceRect, bounds);
    }
}
