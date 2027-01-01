using System.Text.Json;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Media;
using Shirobot.Plugin.MyParser.Services;
using SkiaSharp;

namespace Shirobot.Plugin.MyParser.MessageHandling;

/// <summary>Fallback for QQ Official quotes that contain a card image but have no usable message ID.</summary>
internal sealed class ArticleImageReplies(Func<Uri, string?> resolveLocalUrl, HttpMessageHandler? transport = null) : IDisposable
{
    private const int Capacity = 256;
    private const int SampleWidth = 32;
    private const int SampleHeight = 64;
    private readonly Lock _gate = new();
    private readonly Queue<Entry> _entries = new();
    private readonly HttpClient _http = new(transport ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        MaxResponseContentBufferSize = 16 * 1024 * 1024,
        Timeout = TimeSpan.FromSeconds(6),
    };
    private bool _disposed;

    private sealed record Entry(string? InstanceId, ChannelType Type, string ChannelId, DateTimeOffset ExpiresAt,
        Sample Image, Func<MessageEvent, Task> Send);
    private sealed record Sample(double Aspect, SKColor[] Colors);

    public void Register(MessageEvent source, string page, Func<MessageEvent, Task> send)
    {
        if (source.Platform != "qq-official") return;
        try
        {
            using var image = OpenPage(page);
            if (image is null || ReadSample(image) is not { } sample) return;
            lock (_gate)
            {
                if (_disposed) return;
                Prune();
                if (_entries.Count >= Capacity) _entries.Dequeue();
                _entries.Enqueue(new Entry(source.InstanceId, source.Channel.Type, source.Channel.Id,
                    DateTimeOffset.UtcNow + ReplyDownloadSubscriptions.Lifetime, sample, send));
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or FormatException)
        {
            ParseTaskLog.Warning($"读取图文卡图片失败: {FailureLogDetails.Describe(ex)}");
        }
    }

    public bool CanHandle(MessageEvent message)
    {
        if (GetQuotedImage(message) is null) return false;
        lock (_gate)
        {
            Prune();
            return _entries.Any(entry => InChannel(entry, message));
        }
    }

    public async Task HandleAsync(MessageEvent message, CancellationToken cancellationToken)
    {
        if (GetQuotedImage(message) is not { } url) return;
        try
        {
            using var transfer = ParseTaskLog.BeginTransfer(ParseTaskStage.Downloading, "QQ 引用卡片");
            var bytes = await _http.GetByteArrayAsync(url, cancellationToken).ConfigureAwait(false);
            transfer.Complete(bytes.Length);
            using var stream = new MemoryStream(bytes, writable: false);
            if (ReadSample(stream) is not { } quote) return;

            Func<MessageEvent, Task>? send = null;
            lock (_gate)
            {
                Prune();
                // Pages of the same article share one reply action. Another plausible article makes the quote ambiguous.
                var matches = _entries.Where(entry => InChannel(entry, message) && Distance(entry.Image, quote) <= 5)
                    .Select(entry => entry.Send).Distinct().Take(2).ToArray();
                if (matches is [var match]) send = match;
            }
            if (send is null)
            {
                ParseTaskLog.Skip("没有唯一匹配的引用卡片");
                return;
            }
            message.MarkHandled();
            await send(message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ObjectDisposedException)
        {
            ParseTaskLog.Fail("读取 QQ 引用图文卡失败");
            ParseTaskLog.Warning($"读取 QQ 引用图文卡失败: {FailureLogDetails.Describe(ex)}");
        }
    }

    private static Uri? GetQuotedImage(MessageEvent message)
    {
        if (message.Platform != "qq-official" || message.Sender.IsBot || message.GetQuote() is null
            || ReplyDownloadSubscriptions.ParseImageNumbers(message.GetPlainText()) is not [_]
            || message.Raw is not JsonElement { ValueKind: JsonValueKind.Object } raw
            || !raw.TryGetProperty("resolved_reply_chain", out var chain)
            || chain.ValueKind != JsonValueKind.Array || chain.GetArrayLength() == 0)
            return null;

        var head = chain[0];
        if (head.ValueKind != JsonValueKind.Object
            || !head.TryGetProperty("sender", out var sender) || sender.ValueKind != JsonValueKind.Object
            || !sender.TryGetProperty("id", out var id)
            || id.ValueKind != JsonValueKind.String || !id.ValueEquals("unknown")
            || !head.TryGetProperty("segments", out var segments)
            || segments.ValueKind != JsonValueKind.Array || segments.GetArrayLength() != 1
            || segments[0].ValueKind != JsonValueKind.Object
            || !segments[0].TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !type.ValueEquals("image")
            || !segments[0].TryGetProperty("url", out var image) || image.ValueKind != JsonValueKind.String
            || !Uri.TryCreate(image.GetString(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            return null;

        return uri.Host is "multimedia.nt.qq.com.cn" or "multimedia.nt.qq.com" or "gchat.qpic.cn" ? uri : null;
    }

    private Stream? OpenPage(string source)
    {
        if (source.StartsWith("base64://", StringComparison.OrdinalIgnoreCase))
            return new MemoryStream(MediaUriFormatter.DecodeBase64Uri(source), writable: false);
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri)) return null;
        var path = uri.IsFile ? uri.LocalPath : resolveLocalUrl(uri);
        return path is null ? null : File.OpenRead(path);
    }

    private static Sample? ReadSample(Stream stream)
    {
        using var codec = SKCodec.Create(stream);
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > 64_000_000) return null;
        var scale = Math.Min(1f, Math.Max(256f / codec.Info.Width, 512f / codec.Info.Height));
        var dimensions = codec.GetScaledDimensions(scale);
        using var decoded = SKBitmap.Decode(codec, new SKImageInfo(dimensions.Width, dimensions.Height));
        using var thumbnail = new SKBitmap(SampleWidth, SampleHeight);
        if (decoded is null || !decoded.ScalePixels(thumbnail, new SKSamplingOptions(SKCubicResampler.Mitchell)))
            return null;
        return new Sample((double)codec.Info.Width / codec.Info.Height, thumbnail.Pixels);
    }

    private static double Distance(Sample left, Sample right)
    {
        if (Math.Abs(left.Aspect / right.Aspect - 1) > 0.025) return double.PositiveInfinity;
        var total = 0;
        for (var index = 0; index < left.Colors.Length; index++)
        {
            var a = left.Colors[index];
            var b = right.Colors[index];
            total += Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);
        }
        return (double)total / (3 * left.Colors.Length);
    }

    private static bool InChannel(Entry entry, MessageEvent message) =>
        entry.InstanceId == message.InstanceId && entry.Type == message.Channel.Type && entry.ChannelId == message.Channel.Id;

    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        while (_entries.TryPeek(out var entry) && entry.ExpiresAt <= now) _entries.Dequeue();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _entries.Clear();
        }
        _http.Dispose();
    }
}
