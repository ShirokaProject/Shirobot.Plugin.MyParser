using Avalonia.Controls;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.Parsing;
using SkiaSharp;

internal static class CardCompressionVerification
{
    private static readonly byte[] Photo = CreatePng();
    private static readonly byte[] Transparent = CreatePng(transparent: true);
    private static readonly byte[] Monochrome = CreatePng(monochrome: true);

    internal static async Task VerifyAsync(
        IProviderHostServices services, CardMessages messages, int protocol, HttpClient http)
    {
        foreach (var (name, input, extension, mime) in new[]
        {
            ("photo", Photo, ".jpg", "image/jpeg"),
            ("transparent", Transparent, ".webp", "image/webp"),
            ("monochrome", Monochrome, ".png", "image/png"),
            ("small", CardRender.Png, ".png", "image/png"),
        })
        {
            CardRender.OutputOverride = input;
            string uri;
            try { uri = await services.RenderCardUriAsync<Border>(null, "compression", name); }
            finally { CardRender.OutputOverride = null; }

            var actual = await ReadAsync(uri, protocol, http, mime);
            if (extension != ".png")
            {
                if (actual.Length >= input.Length)
                    throw new Exception("Card was not compressed before publication.");
                using var decoded = SKBitmap.Decode(actual);
                if (decoded.Width != 768 || decoded.Height != 1024)
                    throw new Exception("Card compression resized the image.");
                if (extension == ".jpg" && (actual[0] != 0xff || actual[1] != 0xd8))
                    throw new Exception("Opaque card was not JPEG.");
                if (extension == ".webp" && decoded.GetPixel(0, 0).Alpha != 0)
                    throw new Exception("Transparent card lost its alpha channel.");
            }
            else if (!input.SequenceEqual(actual))
                throw new Exception($"Card compression changed {name}.");

            if (protocol != 0 && Path.GetExtension(new Uri(uri).AbsolutePath) != extension)
                throw new Exception("Card extension does not match encoding.");
            var message = new MessageEvent
            {
                Platform = "qq", MessageId = "source", Channel = Channel.Group("test"),
                Sender = new User("tester"), Segments = [],
            };
            await services.SendImageAsync(message, new ImageSegment(uri));
            if (messages.LastUri != uri) throw new Exception("Upload did not use the prepared card.");
        }

        if (protocol is 1 or 2) await VerifyFileCardAllocationsAsync(services, protocol, http);

        if (protocol == 0 && Environment.GetEnvironmentVariable("CARD_COMPRESSION_INPUT") is { Length: > 0 } path)
        {
            var png = await File.ReadAllBytesAsync(path);
            var uri = await services.BuildRenderedCardUriAsync(png, "compression", "sample");
            var output = Convert.FromBase64String(uri[9..]);
            using var before = SKBitmap.Decode(png);
            using var after = SKBitmap.Decode(output);
            if (before.Width != after.Width || before.Height != after.Height)
                throw new Exception("Sample card dimensions changed.");
            Console.WriteLine($"Card compression: {png.Length:N0} -> {output.Length:N0} bytes, {after.Width}x{after.Height}.");
        }
        Console.WriteLine($"Rendered card compression and upload verified: protocol={protocol}");
    }

    private static async Task VerifyFileCardAllocationsAsync(IProviderHostServices services, int protocol, HttpClient http)
    {
        // The fixture already owns the PNG and both encoder and transport have warmed up above.
        // Read outputs outside the measurement so only publishing is subject to the allocation budget.
        CardRender.OutputOverride = Photo;
        try
        {
            var uris = new string[3];
            var before = GC.GetTotalAllocatedBytes(true);
            for (var i = 0; i < uris.Length; i++)
                uris[i] = await services.RenderCardUriAsync<Border>(null, "compression", $"large-{i}");
            var allocated = GC.GetTotalAllocatedBytes(true) - before;
            if (allocated >= Photo.Length)
                throw new Exception($"Publishing {uris.Length} cards allocated {allocated} bytes for a {Photo.Length}-byte PNG.");
            foreach (var uri in uris)
            {
                var jpeg = await ReadAsync(uri, protocol, http, "image/jpeg");
                if (jpeg.Length >= Photo.Length || jpeg[0] != 0xff || jpeg[1] != 0xd8)
                    throw new Exception("Expected a compressed JPEG for each streamed card.");
            }
        }
        finally { CardRender.OutputOverride = null; }
    }

    private static async Task<byte[]> ReadAsync(string uri, int protocol, HttpClient http, string mime)
    {
        if (protocol == 0) return Convert.FromBase64String(uri[9..]);
        if (protocol == 1) return await File.ReadAllBytesAsync(new Uri(uri).LocalPath);
        using var response = await http.GetAsync(uri);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != mime)
            throw new Exception("Compressed card has incorrect HTTP MIME type.");
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static byte[] CreatePng(bool transparent = false, bool monochrome = false)
    {
        using var bitmap = new SKBitmap(768, 1024, SKColorType.Bgra8888, SKAlphaType.Premul);
        var random = new Random(42);
        var pixels = new SKColor[bitmap.Width * bitmap.Height];
        for (var index = 0; index < pixels.Length; index++)
        {
            var value = random.Next();
            pixels[index] = monochrome
                ? (value & 1) == 0 ? SKColors.Black : SKColors.White
                : new SKColor((byte)value, (byte)(value >> 8), (byte)(value >> 16), 255);
        }
        if (transparent) pixels[0] = SKColors.Transparent;
        bitmap.Pixels = pixels;
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }
}
