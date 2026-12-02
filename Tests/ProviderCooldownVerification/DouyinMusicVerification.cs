using System.Net;
using System.Reflection;
using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Parsing;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class DouyinMusicVerification
{
    private const string MusicId = "7410724381992700672";
    private const string Direct = "https://www.douyin.com/music/" + MusicId;
    private const string ShortPath = "/myparser-fixture/";
    internal static readonly string Share = $"5- @测试用户创作的原声 >> https://v.douyin.com{ShortPath} 1@2.com :3pm";
    private const string Detail = """
        {"status_code":0,"music_info":{"id":7410724381992700672,"title":"@三帅创作的原声","author":"三帅",
        "duration":27,"is_original_sound":true,"album":"示例专辑","artists":[{"name":"示例艺人"}],
        "user_count":5134,"music_collect_count":0,"material_use_count":10051,
        "play_url":{"url_list":["javascript:invalid","https://example.com/audio.mp3"]}}}
        """;

    public static async Task VerifyAsync()
    {
        var handler = typeof(DouyinParseProvider).Assembly
            .GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", throwOnError: true)!;
        var match = handler.GetMethod("IsDouyinMusicVideoReply", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool IsMp4(string text) => (bool)match.Invoke(null, [text])!;
        Check(IsMp4("mp4") && IsMp4(" MP4 ") && !IsMp4("mp3") && !IsMp4("给我 mp4"),
            "The original sound video reply must only match the mp4 keyword.");

        var requests = new List<string>();
        using var http = new HttpClient(new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri.AbsolutePath);
            if (uri.Host == "v.douyin.com")
                return Reply(new HttpRequestMessage(HttpMethod.Get, Direct + "?modal_id=1234567890123456789"),
                    """<script>window._ROUTER_DATA={"aweme_id":"1234567890123456789"};</script>""");
            Check(uri.Host == "api5-normal-c-hl.amemv.com" && uri.Query.Contains($"music_id={MusicId}"),
                "Music must not be parsed through the video or gallery endpoints.");
            Check(!request.Headers.Contains("Cookie"), "Do not send the configured web Cookie to the mobile API.");
            return Reply(request, Detail);
        }));
        using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig(), http));
        Check(provider.CanHandle(Share) && provider.CanHandle(Direct)
            && provider.CanHandle($"https://www.iesdouyin.com/share/music/{MusicId}/"), "Music link recognition failed.");
        Check(!provider.CanHandle($"https://example.com/music/{MusicId}")
            && !provider.CanHandle($"https://www.douyin.com/music/{MusicId}/extra"), "Unrelated URLs must not match.");
        Check(provider.CanHandle($"https://www.douyin.com/video/{MusicId}")
            && provider.CanHandle($"https://www.douyin.com/note/{MusicId}"), "Video and gallery recognition regressed.");

        var media = await provider.ParseAsync(Share);
        Check(requests.SequenceEqual([ShortPath, "/aweme/v1/music/detail/"]), "Short links must expand before detail.");
        Check(media.Kind == ParsedMediaKind.Track && media.MediaId == MusicId && media.SourceUrl == Direct
            && media.AuthorName == "三帅", "Standalone music mapping or ID precision failed.");
        Check(media.Assets.Single() is { Kind: MediaAssetKind.Audio, Url: "https://example.com/audio.mp3" }
            && media.Content.Count == 0, "Only the original audio should be delivered.");
        Check(media.Assets.Single().FileNamePrefix == "抖音原声", "Standalone sound files should use a short name.");
        Check(media.Attributes["music_collect_count"] == "0" && media.Attributes["music_user_count"] == "5134"
            && media.Attributes["music_material_use_count"] == "10051", "Music metrics must remain separate, including zero.");
        Check(media.Attributes["music_album"] == "示例专辑" && media.Attributes["music_artists"] == "示例艺人",
            "Album and artist metadata were lost.");

        using var fallbackHttp = new HttpClient(new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api5-normal-c-hl.amemv.com")
                return Reply(request, """{"status_code":0,"music_info":{"id_str":"1234567890123456789"}}""");
            if (uri.AbsolutePath == "/aweme/v1/web/music/detail/")
                return Reply(request, "", HttpStatusCode.Forbidden);
            var ssr = $$$$"""{"music_info":{"id_str":"1234567890123456789","title":"other"},"page":{"musicInfo":{"id_str":"{{{{MusicId}}}}","title":"matched"}}}""";
            return Reply(request, $"<script id='RENDER_DATA'>{Uri.EscapeDataString(ssr)}</script>");
        }));
        using var fallback = new DouyinParseProvider(new DouyinParser(new PluginConfig(), fallbackHttp));
        var metadataOnly = await fallback.ParseAsync(Direct);
        Check(metadataOnly.Title == "matched" && metadataOnly.Kind == ParsedMediaKind.Track
            && metadataOnly.Assets.Count == 0 && !metadataOnly.Attributes.ContainsKey("music_collect_count")
            && !metadataOnly.Attributes.ContainsKey("music_album"), "SSR must match the ID and must not manufacture metadata or audio.");

        using var invalidHttp = new HttpClient(new StubHandler(request => Reply(request, """{"status_code":0,"music_info":{"id_str":"0"}}""")));
        using var invalid = new DouyinParseProvider(new DouyinParser(new PluginConfig(), invalidHttp));
        try
        {
            await invalid.ParseAsync(Direct);
            throw new InvalidOperationException("An unrelated music ID must not parse.");
        }
        catch (DouyinParseException) { }
        Console.WriteLine("Douyin standalone music verification passed.");
    }

    public static async Task VerifyLiveAsync(string share)
    {
        using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig()));
        var media = await provider.ParseAsync(share);
        Check(media.Kind == ParsedMediaKind.Track, "Live share did not resolve to a track.");
        Console.WriteLine($"{media.MediaId}: {media.Title}, duration_ms={media.Attributes.GetValueOrDefault("duration_ms")}, audio={media.Assets.Count}");
        if (media.Assets.FirstOrDefault() is { } audio)
        {
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, audio.Url);
            foreach (var header in audio.RequestHeaders) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            request.Headers.Referrer = new Uri(media.SourceUrl!);
            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Check(bytes.Length > 1024 && (bytes.AsSpan().StartsWith("ID3"u8) || bytes[0] == 0xff && (bytes[1] & 0xe0) == 0xe0),
                "The returned audio is not an MP3.");
            Console.WriteLine($"Downloaded MP3: {bytes.Length} bytes.");
        }
    }

    private static HttpResponseMessage Reply(HttpRequestMessage request, string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { RequestMessage = request, Content = new StringContent(content) };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
