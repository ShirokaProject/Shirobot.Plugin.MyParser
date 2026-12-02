using System.Net;
using System.Text.RegularExpressions;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Utility;
using ShiroBot.SDK.Models;
using VideoLibrary;

namespace MyParser.Provider.YouTube;

[MyParserProvider("youtube")]
public sealed class YouTubeProviderModule : MyParserProviderModuleBase, IProviderAutoParsePolicy, IProviderResultMessageClassifier, IProviderMediaCardRendererFactory
{
    public override string Id => "youtube";
    public override string DisplayName => "YouTube";
    public override IReadOnlyList<IParseProvider> CreateProviders(PluginConfig config) => [new YouTubeParseProvider(config)];
    public IProviderMediaCardRenderer CreateMediaCardRenderer(ProviderCardRenderContext context) => new YouTubeMediaCardRenderer(context);
    public bool IsAutoParseEnabled(PluginConfig config) => config.AutoParseYouTubeLinks;
    public bool IsPluginResultMessage(string text) => text.StartsWith("YouTube 解析", StringComparison.OrdinalIgnoreCase);
}

internal sealed record YouTubeResult(string Id, string Title, string Url, IReadOnlyList<ProviderMuxedMediaStream> Videos, IReadOnlyList<ProviderMuxedMediaStream> Audios)
{
    public string CoverUrl => $"https://i.ytimg.com/vi/{Id}/hqdefault.jpg";
}

internal sealed partial class YouTubeParseProvider(PluginConfig config) : IParseProvider
{
    public string Id => "youtube";
    public string Name => "YouTube";

    public bool CanHandle(string text) => TryExtractVideoId(text) is not null;

    public async Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        var id = TryExtractVideoId(text) ?? throw new InvalidOperationException("未找到 YouTube 视频链接。");
        var url = $"https://www.youtube.com/watch?v={id}";
        var youtube = string.IsNullOrWhiteSpace(config.HttpProxy)
            ? VideoLibrary.YouTube.Default
            : new ProxiedYouTube(config.HttpProxy);
        var statsTask = FetchWatchPageStatsAsync(id, cancellationToken);
        var streams = (await youtube.GetAllVideosAsync(url)
            .WaitAsync(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 300)), cancellationToken)).ToList();
        var videos = streams.Where(v => v is { Format: VideoFormat.Mp4, AdaptiveKind: AdaptiveKind.Video, Resolution: > 0, FormatCode: >= 394 and <= 402 })
            .OrderByDescending(v => v.Resolution).ToArray();
        var audios = streams.Where(v => v is { AudioFormat: AudioFormat.Aac, FormatCode: 139 or 140 or 141 or 599 })
            .OrderByDescending(v => v.AudioBitrate).ToArray();
        if (videos.Length == 0) throw new InvalidOperationException("未找到可用的 AV1 MP4 视频流。");
        if (audios.Length == 0) throw new InvalidOperationException("未找到可用的 AAC 音频流。");
        var result = new YouTubeResult(id, videos[0].Title, url,
            videos.Select(v => ToStream(v, false)).ToArray(), audios.Select(v => ToStream(v, true)).ToArray());
        var info = videos[0].Info;
        var attributes = new Dictionary<string, string>
        {
            ["video_quality"] = result.Videos[0].QualityName,
            ["audio_quality"] = result.Audios[0].QualityName,
        };
        if (info is { LengthSeconds: > 0 }) attributes["duration_seconds"] = info.LengthSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (likes, views) = await statsTask.ConfigureAwait(false);
        if (likes is { } likeCount) attributes["likes"] = likeCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (views is { } viewCount) attributes["views"] = viewCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new ParsedMedia
        {
            ProviderId = Id, ProviderName = Name, MediaId = id, SourceUrl = url,
            Title = result.Title, CoverUrl = result.CoverUrl, Kind = ParsedMediaKind.Video,
            AuthorName = string.IsNullOrWhiteSpace(info?.Author) ? null : info.Author.Trim(),
            Attributes = attributes,
            Assets = result.Videos.Select(stream => new MediaAsset
                { Kind = MediaAssetKind.Video, Url = stream.Url, Label = stream.QualityName, CacheKey = $"youtube:{id}", FileNamePrefix = "youtube", QualityId = stream.QualityId, Height = stream.Height, Codec = stream.CodecName, RequestHeaders = new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0" } })
                .Concat(result.Audios.Select(stream => new MediaAsset
                { Kind = MediaAssetKind.Audio, Url = stream.Url, Label = stream.QualityName, CacheKey = $"youtube:{id}", FileNamePrefix = "youtube", QualityId = stream.QualityId, Codec = stream.CodecName, RequestHeaders = new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0" } })).ToArray(),
        };
    }

    /// <summary>
    /// VideoLibrary 不提供点赞 / 播放数，从观看页内嵌的 JSON 里取 "likeCount" / "viewCount"。
    /// 只用于卡片展示：失败或超时都返回空，不影响解析。
    /// </summary>
    private async Task<(long? Likes, long? Views)> FetchWatchPageStatsAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 30)));
            var proxy = HttpProxySettings.Create(config.HttpProxy);
            using var handler = new HttpClientHandler
            {
                Proxy = proxy,
                UseProxy = proxy is not null,
                AutomaticDecompression = DecompressionMethods.All,
            };
            using var client = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://www.youtube.com/watch?v={id}&hl=en");
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130 Safari/537.36");
            request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            request.Headers.TryAddWithoutValidation("Cookie", "CONSENT=YES+cb");
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return (null, null);
            var html = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return (ParseCount(LikeCountRegex().Match(html)), ParseCount(ViewCountRegex().Match(html)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser YouTube 点赞/播放数获取失败: id={id}, error={ex.GetType().Name}");
            return (null, null);
        }

        static long? ParseCount(Match match) =>
            match.Success && long.TryParse(match.Groups[1].Value, out var value) && value >= 0 ? value : null;
    }

    [GeneratedRegex(@"""likeCount"":""?(\d+)")]
    private static partial Regex LikeCountRegex();

    [GeneratedRegex(@"""viewCount"":""(\d+)""")]
    private static partial Regex ViewCountRegex();

    private static ProviderMuxedMediaStream ToStream(YouTubeVideo video, bool audio) =>
        new(video.FormatCode.ToString(), video.Uri, [], audio ? video.AudioBitrate : video.Resolution,
            audio ? $"{video.AudioBitrate}kbps AAC" : $"{video.Resolution}p AV1",
            0, audio ? 0 : video.Resolution, 0, audio ? "AAC" : "AV1", audio);

    private static string? TryExtractVideoId(string text)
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

internal sealed class ProxiedYouTube(string proxyAddress) : VideoLibrary.YouTube
{
    protected override HttpMessageHandler MakeHandler()
    {
        var cookies = new CookieContainer();
        cookies.Add(new Uri(VideoLibrary.YouTube.YoutubeUrl), new Cookie("CONSENT", "YES+cb", "/", ".youtube.com"));
        var proxy = HttpProxySettings.Create(proxyAddress);
        return new HttpClientHandler
        {
            Proxy = proxy,
            UseProxy = proxy is not null,
            CookieContainer = cookies,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
    }
}
