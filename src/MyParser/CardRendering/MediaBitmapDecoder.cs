using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Shirobot.Plugin.MyParser.Media;
using SkiaSharp;

namespace Shirobot.Plugin.MyParser.CardRendering;

public static class MediaBitmapDecoder
{
    public static bool IsAnimatedImage(string? localPath, string? uri)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
            {
                using var stream = File.OpenRead(localPath);
                return IsAnimatedStream(stream);
            }

            if (!string.IsNullOrWhiteSpace(uri) && uri.StartsWith("base64://", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = MediaUriFormatter.DecodeBase64Uri(uri);
                using var stream = new MemoryStream(bytes);
                return IsAnimatedStream(stream);
            }
        }
        catch (Exception)
        {
            // Fall back to static when header/codec inspection fails.
        }

        return false;
    }

    private static bool IsAnimatedStream(Stream stream)
    {
        Span<byte> header = stackalloc byte[6];
        var read = stream.Read(header);
        if (read == 6 && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F'
            && header[3] == (byte)'8' && (header[4] == (byte)'7' || header[4] == (byte)'9') && header[5] == (byte)'a')
        {
            return true;
        }

        stream.Position = 0;
        using var codec = SKCodec.Create(stream);
        return codec is not null && codec.FrameCount > 1;
    }

    public static Bitmap? DecodeBase64ImageForRender(string uri) => DecodeBase64ImageForRender(uri, 1600, 1600);

    internal static Bitmap? DecodeBase64ImageForRender(string uri, int maxWidth, int maxHeight)
    {
        if (!uri.StartsWith("base64://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var bytes = MediaUriFormatter.DecodeBase64Uri(uri);
        using var stream = new MemoryStream(bytes);
        return Decode(stream, maxWidth, maxHeight);
    }

    public static Bitmap? DecodeImageFileForRender(string path) => DecodeImageFileForRender(path, 1600, 1600);

    internal static Bitmap? DecodeImageFileForRender(string path, int maxWidth, int maxHeight)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        using var stream = File.OpenRead(path);
        return Decode(stream, maxWidth, maxHeight);
    }

    private static Bitmap Decode(Stream stream, int maxWidth, int maxHeight)
    {
        using var codec = SKCodec.Create(stream)
            ?? throw new InvalidDataException("无法解码卡片图片。");
        var info = codec.Info;
        var scale = Math.Min(1f, Math.Min((float)maxWidth / info.Width, (float)maxHeight / info.Height));
        var size = codec.GetScaledDimensions(scale);
        var width = Math.Max(1, (int)Math.Round(info.Width * scale));
        var height = Math.Max(1, (int)Math.Round(info.Height * scale));
        return CreateBitmap(width, height, target =>
        {
            if (size.Width == width && size.Height == height)
            {
                DecodePixels(codec, target.Info, target.GetPixels(), target.RowBytes);
                return;
            }

            // Some codecs can only downsample in fixed steps. Scale the remaining distance once.
            using var decoded = new SKBitmap(target.Info.WithSize(size));
            DecodePixels(codec, decoded.Info, decoded.GetPixels(), decoded.RowBytes);
            if (!decoded.ScalePixels(target, new SKSamplingOptions(SKCubicResampler.CatmullRom)))
                throw new InvalidDataException("无法缩放卡片图片。");
        });
    }

    private static void DecodePixels(SKCodec codec, SKImageInfo info, IntPtr address, int stride)
    {
        var result = codec.GetPixels(info, address, stride, SKCodecOptions.Default);
        if (result != SKCodecResult.Success) throw new InvalidDataException($"卡片图片解码失败: {result}");
    }

    // Skia borrows the Avalonia pixels only while locked. No intermediate PNG or second decode.
    internal static Bitmap CreateBitmap(int width, int height, Action<SKPixmap> write)
    {
        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        try
        {
            using var frame = bitmap.Lock();
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var target = new SKPixmap(info, frame.Address, frame.RowBytes);
            write(target);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }
}
