using SkiaSharp;

namespace Shirobot.Plugin.MyParser.Services;

internal static class RenderedCardCompression
{
    private const int MinimumBytes = 128 * 1024;
    private const long MaximumPixels = 64_000_000;
    private static readonly SemaphoreSlim Slots = new(2);

    internal static async Task<(byte[] Bytes, string Extension)> CompressAsync(
        byte[] png, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (png.Length < MinimumBytes) return (png, ".png");

        await Slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Compress(png, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            DiagnosticLog.Warning($"MyParser 卡片压缩失败，保留 PNG: {ex.GetType().Name}: {ex.Message}");
            return (png, ".png");
        }
        finally
        {
            Slots.Release();
        }
    }

    private static (byte[] Bytes, string Extension) Compress(byte[] png, CancellationToken cancellationToken)
    {
        using var stream = new SKMemoryStream(png);
        using var codec = SKCodec.Create(stream);
        if (codec is null || codec.FrameCount > 1
            || (long)codec.Info.Width * codec.Info.Height > MaximumPixels)
            return (png, ".png");

        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) return (png, ".png");
        using var pixels = bitmap.PeekPixels();
        // Rendered PNGs often declare alpha even when every pixel is opaque.
        if (pixels is null) return (png, ".png");
        var opaque = pixels.ComputeIsOpaque();
        cancellationToken.ThrowIfCancellationRequested();
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(opaque ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Webp, opaque ? 92 : 90);
        cancellationToken.ThrowIfCancellationRequested();
        return encoded is not null && encoded.Size < png.Length
            ? (encoded.ToArray(), opaque ? ".jpg" : ".webp")
            : (png, ".png");
    }
}
