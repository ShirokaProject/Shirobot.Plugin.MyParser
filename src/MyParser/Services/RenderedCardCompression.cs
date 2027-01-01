using SkiaSharp;

namespace Shirobot.Plugin.MyParser.Services;

internal static class RenderedCardCompression
{
    private const int MinimumBytes = 128 * 1024;
    private const long MaximumPixels = 64_000_000;
    private static readonly SemaphoreSlim Slots = new(2);

    internal static Task<EncodedCard?> TryEncodeAsync(byte[] png, CancellationToken cancellationToken, bool preserveDetail = false) =>
        TryEncodeAsync(png.Length, () => SKCodec.Create(new MemoryStream(png, writable: false)), cancellationToken, preserveDetail);

    internal static async Task<string> SaveFileAsync(string source, string destinationStem, CancellationToken cancellationToken,
        bool preserveDetail = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var encoded = await TryEncodeAsync(new FileInfo(source).Length, () => SKCodec.Create(source),
            cancellationToken, preserveDetail).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (encoded is not null) return encoded.Save(destinationStem, cancellationToken);
        // The renderer already wrote a PNG. Transfer it directly when recompression would not help.
        var path = destinationStem + ".png";
        File.Move(source, path);
        if (cancellationToken.IsCancellationRequested)
        {
            File.Delete(path);
            cancellationToken.ThrowIfCancellationRequested();
        }
        return path;
    }

    internal sealed record EncodedCard(SKData Data, string Extension) : IDisposable
    {
        public string Save(string destinationStem, CancellationToken cancellationToken)
        {
            var path = destinationStem + Extension;
            var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            try
            {
                using (output) output.Write(Data.AsSpan());
                cancellationToken.ThrowIfCancellationRequested();
                return path;
            }
            catch
            {
                File.Delete(path);
                throw;
            }
        }

        public void Dispose() => Data.Dispose();
    }

    private static async Task<EncodedCard?> TryEncodeAsync(long length, Func<SKCodec?> open, CancellationToken cancellationToken,
        bool preserveDetail)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (length < MinimumBytes || preserveDetail && length <= ImageUploadPreparation.MaxBytes) return null;

        await Slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Compress(length, open, cancellationToken, preserveDetail), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            DiagnosticLog.Warning($"MyParser 卡片压缩失败，保留 PNG: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            Slots.Release();
        }
    }

    private static EncodedCard? Compress(long length, Func<SKCodec?> open, CancellationToken cancellationToken, bool preserveDetail)
    {
        using var codec = open();
        if (codec is null || codec.FrameCount > 1
            || (long)codec.Info.Width * codec.Info.Height > MaximumPixels)
            return null;

        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) return null;
        bitmap.SetImmutable();
        using var pixels = bitmap.PeekPixels();
        // Rendered PNGs often declare alpha even when every pixel is opaque.
        if (pixels is null) return null;
        var opaque = pixels.ComputeIsOpaque();
        cancellationToken.ThrowIfCancellationRequested();
        if (preserveDetail) return EncodeArticlePage(pixels, opaque, cancellationToken);

        using var image = SKImage.FromBitmap(bitmap);
        var encoded = image.Encode(opaque ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Webp, 88);
        if (encoded is not null && encoded.Size < length && !cancellationToken.IsCancellationRequested)
            return new EncodedCard(encoded, opaque ? ".jpg" : ".webp");
        encoded?.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private static EncodedCard? EncodeArticlePage(SKPixmap pixels, bool opaque, CancellationToken cancellationToken)
    {
        var lossless = pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 50));
        if (lossless is not null)
        {
            if (lossless.Size <= ImageUploadPreparation.MaxBytes && !cancellationToken.IsCancellationRequested)
                return new EncodedCard(lossless, ".webp");
            lossless.Dispose();
        }

        // Avoid color subsampling on opaque screenshots so colored text stays sharp.
        foreach (var quality in new[] { 94, 88, 82 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var encoded = opaque
                ? pixels.Encode(new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore))
                : pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality));
            if (encoded is null) continue;
            if (encoded.Size <= ImageUploadPreparation.MaxBytes && !cancellationToken.IsCancellationRequested)
                return new EncodedCard(encoded, opaque ? ".jpg" : ".webp");
            encoded.Dispose();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }
}
