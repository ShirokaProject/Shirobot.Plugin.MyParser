using System.Net;
using System.Globalization;
using System.Text.RegularExpressions;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Utility;
using YoutubeExplode;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace MyParser.Provider.YouTube;

[MyParserProvider("youtube")]
public sealed class YouTubeProviderModule : MyParserProviderModuleBase, IProviderAutoParsePolicy, IProviderAvailabilityPolicy, IProviderResultMessageClassifier, IProviderMediaCardRendererFactory
{
    public override string Id => "youtube";
    public override string DisplayName => "YouTube";
    public override IReadOnlyList<IParseProvider> CreateProviders(PluginConfig config) => [new YouTubeParseProvider(config)];
    public IProviderMediaCardRenderer CreateMediaCardRenderer(ProviderCardRenderContext context) => new YouTubeMediaCardRenderer(context);
    public bool IsAutoParseEnabled(PluginConfig config) => config.IsPlatformEnabled(SharePlatform.YouTube);
    public bool IsProviderEnabled(PluginConfig config) => config.IsPlatformEnabled(SharePlatform.YouTube);
    public bool IsPluginResultMessage(string text) => text.StartsWith("YouTube 解析", StringComparison.OrdinalIgnoreCase);
}

internal sealed partial class YouTubeParseProvider(PluginConfig config, HttpClient? http = null) : IParseProvider
{
    public string Id => "youtube";
    public string Name => "YouTube";

    public bool CanHandle(string text) => TryExtractVideoId(text) is not null;

    public async Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        var id = TryExtractVideoId(text) ?? throw new InvalidOperationException("未找到 YouTube 视频链接。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 300)));
        using var ownedHttp = http is null ? CreateHttpClient(config) : null;
        using var youtube = new YoutubeClient(http ?? ownedHttp!);
        var video = await youtube.Videos.GetAsync(id, timeout.Token).ConfigureAwait(false);
        var manifest = await youtube.Videos.Streams.GetManifestAsync(id, timeout.Token).ConfigureAwait(false);
        return CreateMedia(video, manifest);
    }

    internal static ParsedMedia CreateMedia(Video video, StreamManifest manifest)
    {
        var id = video.Id.Value;
        // SharpMP4 can copy these MP4 tracks without transcoding. WebM/VP9/Opus
        // are deliberately excluded from the managed MP4 merge path.
        var videos = manifest.GetVideoOnlyStreams()
            .Where(s => s.Container == Container.Mp4 && IsSupportedVideoCodec(s.VideoCodec))
            .OrderByDescending(s => s.VideoQuality.MaxHeight)
            .ThenBy(s => s.VideoCodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenByDescending(s => s.VideoQuality.Framerate)
            .ThenByDescending(s => s.Bitrate.BitsPerSecond).ToArray();
        var audios = manifest.GetAudioOnlyStreams()
            .Where(s => s.Container == Container.Mp4 && IsAac(s.AudioCodec))
            .OrderByDescending(s => s.IsAudioLanguageDefault == true)
            .ThenByDescending(s => s.Bitrate.BitsPerSecond).ToArray();
        MediaAsset[] assets;
        if (videos.Length > 0 && audios.Length > 0)
        {
            // Avoid selecting a different dubbed language when falling back by size.
            var language = audios[0].AudioLanguage;
            assets = videos.Select(ToVideoAsset)
                .Concat(audios.Where(s => s.AudioLanguage == language).Select(ToAudioAsset)).ToArray();
        }
        else
        {
            // Some YouTube clients expose only a combined MP4 stream. It already
            // contains audio, so sending a single video asset skips track merging.
            assets = manifest.GetMuxedStreams()
                .Where(s => s.Container == Container.Mp4 && IsSupportedVideoCodec(s.VideoCodec) && IsAac(s.AudioCodec))
                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                .ThenByDescending(s => s.VideoQuality.Framerate)
                .Select(ToVideoAsset).ToArray();
        }
        if (assets.Length == 0)
            throw new InvalidOperationException("未找到可用的 YouTube MP4 音视频流（需要 H.264/AV1 视频及 AAC 音频）。");
        var attributes = new Dictionary<string, string>
        {
            ["video_quality"] = assets[0].Label!,
            ["views"] = video.Engagement.ViewCount.ToString(CultureInfo.InvariantCulture),
            ["likes"] = video.Engagement.LikeCount.ToString(CultureInfo.InvariantCulture),
        };
        if (video.Duration is { TotalSeconds: > 0 } duration)
            attributes["duration_seconds"] = duration.TotalSeconds.ToString(CultureInfo.InvariantCulture);
        if (assets.FirstOrDefault(a => a.Kind == MediaAssetKind.Audio) is { } audio)
            attributes["audio_quality"] = audio.Label!;
        return new ParsedMedia
        {
            ProviderId = "youtube", ProviderName = "YouTube", MediaId = id, SourceUrl = video.Url,
            Title = video.Title, Description = video.Description, Kind = ParsedMediaKind.Video,
            CoverUrl = video.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url
                       ?? $"https://i.ytimg.com/vi/{id}/hqdefault.jpg",
            AuthorName = video.Author.ChannelTitle, AuthorId = video.Author.ChannelId.Value,
            Attributes = attributes, Assets = assets,
        };

        MediaAsset ToVideoAsset(IVideoStreamInfo stream) => new()
        {
            Kind = MediaAssetKind.Video, Url = stream.Url, Label = $"{stream.VideoQuality.Label} {VideoCodecName(stream.VideoCodec)}",
            CacheKey = $"youtube:{id}", FileNamePrefix = "youtube", QualityId = stream.VideoQuality.MaxHeight,
            Width = stream.VideoResolution.Width, Height = stream.VideoResolution.Height,
            FrameRate = stream.VideoQuality.Framerate, Codec = VideoCodecName(stream.VideoCodec),
            RequestHeaders = DownloadHeaders(),
        };

        MediaAsset ToAudioAsset(AudioOnlyStreamInfo stream) => new()
        {
            Kind = MediaAssetKind.Audio, Url = stream.Url,
            Label = $"{stream.Bitrate.KiloBitsPerSecond:0}kbps AAC",
            CacheKey = $"youtube:{id}", FileNamePrefix = "youtube",
            QualityId = (int)stream.Bitrate.KiloBitsPerSecond, Codec = "AAC", RequestHeaders = DownloadHeaders(),
        };
    }

    private static bool IsSupportedVideoCodec(string codec) =>
        codec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) || codec.StartsWith("av01", StringComparison.OrdinalIgnoreCase);

    private static bool IsAac(string codec) => codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase);
    private static string VideoCodecName(string codec) => codec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ? "H.264" : "AV1";
    private static Dictionary<string, string> DownloadHeaders() => new() { ["User-Agent"] = "Mozilla/5.0" };

    private static HttpClient CreateHttpClient(PluginConfig config)
    {
        var proxy = HttpProxySettings.Create(config.GetHttpProxy("youtube"));
        return new HttpClient(new HttpClientHandler
        {
            Proxy = proxy, UseProxy = true, AutomaticDecompression = DecompressionMethods.All,
            // An unset plugin proxy must still honor the host's system proxy.
            // YoutubeExplode manages its own consent cookies.
            UseCookies = false,
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static string? TryExtractVideoId(string text)
    {
        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string? id = null;
            if (ShareLinkDomains.IsShortHost(SharePlatform.YouTube, uri.IdnHost))
            {
                id = segments.FirstOrDefault();
            }
            else if (!ShareLinkDomains.IsSiteHost(SharePlatform.YouTube, uri.IdnHost)) continue;
            else if (segments.Length >= 2 && segments[0] is "shorts" or "embed" or "live")
            {
                id = segments[1];
            }
            else if (segments.Length == 1 && string.Equals(segments[0], "watch", StringComparison.OrdinalIgnoreCase))
            {
                id = GetQueryValue(uri.Query, "v");
            }

            if (id is not null && VideoIdRegex().IsMatch(id)) return id;
        }

        return null;
    }

    private static string? GetQueryValue(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (string.Equals(Uri.UnescapeDataString(pair[0]), key, StringComparison.OrdinalIgnoreCase))
                return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : string.Empty;
        }

        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdRegex();
}

internal static class YouTubeThumbnails
{
    public static IEnumerable<string> GetCandidates(string mediaId, string? coverUrl, int width, int height)
    {
        // YouTube's regular thumbnails letterbox Shorts inside a landscape image.
        // oar2 is the original portrait artwork; older uploads may not have one.
        var portraitUrl = width > 0 && height > width
            ? $"https://i.ytimg.com/vi/{Uri.EscapeDataString(mediaId)}/oar2.jpg"
            : null;
        if (portraitUrl is not null) yield return portraitUrl;
        if (!string.IsNullOrWhiteSpace(coverUrl) && coverUrl != portraitUrl) yield return coverUrl;
    }
}
