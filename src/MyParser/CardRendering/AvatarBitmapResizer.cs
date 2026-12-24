using Avalonia.Media.Imaging;
using Shirobot.Plugin.MyParser.Media;
using SkiaSharp;

namespace Shirobot.Plugin.MyParser.CardRendering;

/// <summary>Creates a center-cropped avatar at the card renderer's physical pixel size.</summary>
public static class AvatarBitmapResizer
{
    public static double DefaultDpi => CardRenderSettings.Dpi;
    private static readonly SKSamplingOptions Sampling = new(SKCubicResampler.CatmullRom);

    public static Bitmap? DecodeFile(string path, double displaySize, double? dpi = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return Decode(stream, displaySize, dpi);
    }

    public static Bitmap? DecodeBase64(string uri, double displaySize, double? dpi = null)
    {
        if (!uri.StartsWith("base64://", StringComparison.OrdinalIgnoreCase)) return null;
        using var stream = new MemoryStream(MediaUriFormatter.DecodeBase64Uri(uri));
        return Decode(stream, displaySize, dpi);
    }

    public static Bitmap Decode(Stream stream, double displaySize, double? dpi = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!double.IsFinite(displaySize) || displaySize <= 0) throw new ArgumentOutOfRangeException(nameof(displaySize));
        var renderDpi = dpi ?? DefaultDpi;
        if (!double.IsFinite(renderDpi) || renderDpi <= 0) throw new ArgumentOutOfRangeException(nameof(dpi));
        var pixels = checked((int)Math.Ceiling(displaySize * renderDpi / 96));
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("无法解码头像图片。");
        // Ask JPEG/WebP decoders to downsample before allocating pixels. Keep
        // twice the target size for the existing anti-aliasing/crop pass.
        var scale = Math.Min(1f, pixels * 2f / Math.Min(codec.Info.Width, codec.Info.Height));
        var size = codec.GetScaledDimensions(scale);
        SKImage current;
        using (var decoded = new SKBitmap(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul))
        {
            if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success)
                throw new InvalidDataException("无法解码头像图片。");
            decoded.SetImmutable();
            // The image owns a pixel reference. Releasing the bitmap here lets
            // the full-size pixels be freed after the first reduction.
            current = SKImage.FromBitmap(decoded);
        }
        try
        {
            var side = Math.Min(current.Width, current.Height);
            var source = SKRect.Create((current.Width - side) / 2f, (current.Height - side) / 2f, side, side);
            // Halve large images progressively so fine details do not alias during a large reduction.
            while (side > pixels * 2L)
            {
                var nextSize = side / 2;
                using var surface = SKSurface.Create(new SKImageInfo(nextSize, nextSize, SKColorType.Rgba8888, SKAlphaType.Premul))
                    ?? throw new InvalidOperationException("无法创建头像缩放画布。");
                surface.Canvas.Clear(SKColors.Transparent);
                surface.Canvas.DrawImage(current, source, SKRect.Create(nextSize, nextSize), Sampling);
                var next = surface.Snapshot();
                current.Dispose();
                current = next;
                side = nextSize;
                source = SKRect.Create(side, side);
            }
            return MediaBitmapDecoder.CreateBitmap(pixels, pixels, target =>
            {
                using var surface = SKSurface.Create(target)
                    ?? throw new InvalidOperationException("无法创建头像缩放画布。");
                surface.Canvas.Clear(SKColors.Transparent);
                surface.Canvas.DrawImage(current, source, SKRect.Create(pixels, pixels), Sampling);
            });
        }
        finally
        {
            current.Dispose();
        }
    }
}
