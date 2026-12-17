using System.IO;
using SkiaSharp;
using Shirobot.Plugin.MyParser.Media;
using Shirobot.Plugin.MyParser.MessageHandling;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.Services;

internal sealed class ImageUploadPreparation(
    Func<Uri, string?> resolveLocalUrl,
    Func<byte[], string, Task<string>> publish,
    PluginConfig? config)
{
    internal const int MaxBytes = 5 * 1024 * 1024;
    private const long MaxPixels = 64_000_000;
    private const string Base64Prefix = "base64://";

    public async Task<(string Uri, string? Extension, int Width, int Height)> PrepareAsync(string source)
    {
        if (source.StartsWith(Base64Prefix, StringComparison.OrdinalIgnoreCase))
        {
            if (GetBase64ByteCount(source.AsSpan(Base64Prefix.Length)) <= MaxBytes)
                return (source, null, 0, 0);

            using var input = new MemoryStream(MediaUriFormatter.DecodeBase64Uri(source), writable: false);
            return await CompressPhotoAsync(input).ConfigureAwait(false) is { } compressed
                ? compressed
                : (source, null, 0, 0);
        }

        var path = source;
        var isRemote = false;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
                path = uri.LocalPath;
            else if (uri.Scheme is "https" or "http")
            {
                var registeredPath = resolveLocalUrl(uri);
                isRemote = registeredPath is null;
                if (isRemote)
                {
                    var platform = ShareLinkDomains.FindPlatform(uri.IdnHost);
                    var httpProxy = platform is null ? null : config?.GetHttpProxy(platform);
                    var downloaded = await RemoteImageFetchService.BuildRemoteImageAsync("MyParser", source,
                        null, "upload_image", httpProxy: httpProxy, preferFileUri: true).ConfigureAwait(false);
                    registeredPath = downloaded.LocalPath
                        ?? throw new IOException("无法读取待发送图片。");
                }
                path = registeredPath!;
            }
        }

        await using var file = File.OpenRead(path);
        if (file.Length > MaxBytes && await CompressPhotoAsync(file).ConfigureAwait(false) is { } resized)
            return resized;

        if (!isRemote) return (source, null, 0, 0);

        // 发送实际检查过的远程文件，避免适配器重新获取时拿到另一份内容。
        file.Position = 0;
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes).ConfigureAwait(false);
        return (await publish(bytes, Path.GetExtension(path)).ConfigureAwait(false), null, 0, 0);
    }

    private static long GetBase64ByteCount(ReadOnlySpan<char> source)
    {
        if (source.Length / 4L * 3 <= MaxBytes) return source.Length / 4L * 3;
        long characters = 0;
        var padding = 0;
        foreach (var character in source)
        {
            if (char.IsWhiteSpace(character)) continue;
            characters++;
            if (character == '=') padding++;
        }
        return characters / 4 * 3 - padding;
    }

    private async Task<(string Uri, string? Extension, int Width, int Height)?> CompressPhotoAsync(Stream input)
    {
        using var stream = new SKManagedStream(input, disposeManagedStream: false);
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("无法解码待压缩图片。");
        if (codec.FrameCount > 1) return null;
        if ((long)codec.Info.Width * codec.Info.Height > MaxPixels)
            throw new InvalidDataException("待压缩图片的像素数超过限制。");

        using var bitmap = SKBitmap.Decode(codec) ?? throw new InvalidDataException("无法解码待压缩图片。");
        using var image = SKImage.FromBitmap(bitmap);
        var isOpaque = codec.Info.AlphaType == SKAlphaType.Opaque;
        var format = isOpaque ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png;
        var extension = isOpaque ? ".jpg" : ".png";
        var width = bitmap.Width;
        var height = bitmap.Height;
        var swapAxes = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        while (true)
        {
            var outputWidth = swapAxes ? height : width;
            var outputHeight = swapAxes ? width : height;
            using var surface = SKSurface.Create(new SKImageInfo(outputWidth, outputHeight, SKColorType.Bgra8888,
                isOpaque ? SKAlphaType.Opaque : SKAlphaType.Premul))
                ?? throw new InvalidDataException("无法分配图片压缩缓冲区。");
            surface.Canvas.SetMatrix(OrientationMatrix(codec.EncodedOrigin, width, height));
            surface.Canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear));
            using var output = surface.Snapshot();
            using var encoded = output.Encode(format, 88) ?? throw new InvalidDataException("无法编码压缩图片。");
            if (encoded.Size <= MaxBytes)
                return (await publish(encoded.ToArray(), extension).ConfigureAwait(false), extension, outputWidth, outputHeight);
            if (width == 1 && height == 1)
                throw new InvalidDataException("无法将图片压缩到 5 MiB。");

            var scale = Math.Clamp(Math.Sqrt((double)MaxBytes / encoded.Size) * 0.9, 0.5, 0.85);
            width = Math.Max(1, (int)(width * scale));
            height = Math.Max(1, (int)(height * scale));
        }
    }

    private static SKMatrix OrientationMatrix(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => new(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new(0, -1, height, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new(0, -1, height, -1, 0, width, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new(0, 1, 0, -1, 0, width, 0, 0, 1),
        _ => SKMatrix.Identity,
    };
}
