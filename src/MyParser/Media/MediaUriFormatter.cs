using System.Buffers;
using System.Buffers.Text;

namespace Shirobot.Plugin.MyParser.Media;

internal static class MediaUriFormatter
{
    private const string Base64Prefix = "base64://";
    // All non-final blocks need to be complete Base64 triples to avoid padding in the middle.
    private const int BlockSize = 48 * 1024;

    // Write straight into the final URI. A second UTF-16 copy can exceed the size of the video itself.
    public static string ToBase64Uri(ReadOnlySpan<byte> bytes) => string.Create(
        checked(Base64Prefix.Length + Base64.GetMaxEncodedToUtf8Length(bytes.Length)), bytes,
        static (destination, data) =>
        {
            Base64Prefix.CopyTo(destination);
            if (!Convert.TryToBase64Chars(data, destination[Base64Prefix.Length..], out _))
                throw new InvalidOperationException("无法编码 Base64 媒体。");
        });

    // string.Create provides a synchronous span. Keep the file reads on a worker and write each
    // block into the final string so even a large replay needs only one small input buffer.
    public static Task<string> FileToBase64UriAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            using var file = File.OpenRead(path);
            var length = checked((int)file.Length);
            var chars = checked(Base64Prefix.Length + Base64.GetMaxEncodedToUtf8Length(length));
            cancellationToken.ThrowIfCancellationRequested();
            return string.Create(chars, (file, length, cancellationToken), static (destination, state) =>
            {
                Base64Prefix.CopyTo(destination);
                destination = destination[Base64Prefix.Length..];
                var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(BlockSize, state.length));
                try
                {
                    for (var remaining = state.length; remaining > 0;)
                    {
                        state.cancellationToken.ThrowIfCancellationRequested();
                        var chunk = buffer.AsSpan(0, Math.Min(BlockSize, remaining));
                        state.file.ReadExactly(chunk);
                        if (!Convert.TryToBase64Chars(chunk, destination, out var written))
                            throw new InvalidOperationException("无法编码 Base64 媒体。");
                        destination = destination[written..];
                        remaining -= chunk.Length;
                    }
                    state.cancellationToken.ThrowIfCancellationRequested();
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            });
        }, cancellationToken);

    public static byte[] DecodeBase64Uri(string uri)
    {
        var payload = uri.AsSpan(Base64Prefix.Length);
        if (!Base64.IsValid(payload, out var length)) throw new FormatException("无效的 Base64 媒体。");
        var result = new byte[length];
        if (!Convert.TryFromBase64Chars(payload, result, out _)) throw new FormatException("无效的 Base64 媒体。");
        return result;
    }

    public static string GetUriMode(string uri)
    {
        if (uri.StartsWith(Base64Prefix, StringComparison.OrdinalIgnoreCase)) return "base64";
        if (uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return "file";
        if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "http";
        return "unknown";
    }

    public static string PreviewUri(string? uri, int maxLength = 180)
    {
        if (string.IsNullOrWhiteSpace(uri)) return string.Empty;
        if (uri.StartsWith(Base64Prefix, StringComparison.OrdinalIgnoreCase)) return "base64://...";
        return uri.Length <= maxLength ? uri : uri[..maxLength] + "...";
    }
}
