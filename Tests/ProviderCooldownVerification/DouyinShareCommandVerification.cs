using System.Net;
using System.Text.Json;
using System.Web;
using MyParser.Provider.Douyin.Models;
using MyParser.Provider.Douyin.Parsing;
using MyParser.Provider.Douyin.WorkParsers;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class DouyinShareCommandVerification
{
    private const string ArticleId = "7715043720861027313";
    private const string ShareUrl = "https://www.iesdouyin.com/share/video/" + ArticleId + "/";
    private const string CaronShare = "7-C:/ 09/05 r@e.bN :1pm 【我因为玩服务器和 AI，已经失去和异性正常交流的能力了。】长按复制打开抖音，即可阅读文章 ǚǚC9ZxsQQ5Xb9ˇˇ";
    private const string ArrowShare = "9.:/ z@G.VL 01/15 :6pm 【关于一次被背叛的恋爱】长按复制打开抖音，即可阅读文章 ➝➝uE26AojZWb9➝➝";
    private const string Markdown = "# 第一节\n\n正文段落。\n\n![配图](https://example.com/article.jpg)\n\n> 引用内容";

    public static async Task VerifyAsync()
    {
        await ParseShare_WithoutSign_ResolvesArticleAsync();
        await Article_MusicAndHtmlBreaks_ArePreservedAsync();
        await UpstreamRules_AllFormats_UseCoreWithOfficialCarrierAsync();
        await ParseSharePage_ArticleContent_IsRecognizedAsync();
        await DirectArticle_LowVersionFilter_FetchesBodyAsync();
        await ParseShare_VideoSchema_UsesSharePageAsync();
        await ParseShare_InvalidResponse_StopsBeforeSharePageAsync();
        await ParseShare_ArticleUnavailable_StopsWithoutRetryAsync();
        await ParseShare_DisabledOrAmbiguous_DoesNotRequestAsync();
        Article_InvalidContentOrId_IsRejected();
        Console.WriteLine("Douyin share command verification passed.");
    }

    public static async Task VerifyLiveAsync(string share)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var parser = new DouyinParser(new PluginConfig { SignServerBaseUrl = "", DouyinFetchComments = false }, http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var article = await parser.ParseAsync(share, timeout.Token);
        Check(article.IsArticle && article.ArticleBlocks.Any(block => block.Type == DouyinArticleBlockType.Text),
            "The live share did not return article content.");
        Console.WriteLine($"Live article: {article.AwemeId}, title={article.Title}, blocks={article.ArticleBlocks.Count}, images={article.ArticleBlocks.Count(block => block.Type == DouyinArticleBlockType.Image)}, source={article.SourceUrl}");
    }

    private static async Task ParseShare_WithoutSign_ResolvesArticleAsync()
    {
        foreach (var (text, codeInfo, stringContent) in new[]
        {
            (CaronShare, "C9ZxsQQ5Xb9", true),
            (ArrowShare, "uE26AojZWb9", false),
            ("ǚfejhi0svxYb9➝", "fejhi0svxYb9", true),
            ("ǚǚfejhi0svxYb9➝➝", "fejhi0svxYb9", true),
            ("※abcdefghijkŠ", "abcdefghijk", false),
        })
        {
            var requests = new List<string>();
            using var http = new HttpClient(new StubHandler(request =>
            {
                var uri = request.RequestUri!;
                requests.Add(uri.GetLeftPart(UriPartial.Path));
                if (uri.Host == "aweme.snssdk.com")
                {
                    Check(uri.AbsolutePath == "/aweme/share/carrier/parse/" && request.Method == HttpMethod.Get,
                        "Share commands must use the unsigned carrier GET endpoint.");
                    var query = HttpUtility.ParseQueryString(uri.Query);
                    Check(query.Count == 4 && query["aid"] == "1128" && query["carrier_type"] == "3"
                          && query["code_info"] == codeInfo && query["source_from"] == "",
                        "The extracted command core or carrier parameters were lost during URL encoding.");
                    Check(!request.Headers.Contains("Cookie") && !request.Headers.Contains("X-Gorgon"),
                        "Carrier requests must not require web cookies or App signatures.");
                    return Reply(request, CarrierResponse($"aweme://article/detail?item_id={ArticleId}&enter_from=share"));
                }
                Check(uri.Host == "search5-search-lq.amemv.com" && uri.AbsolutePath == "/aweme/v1/search/long_article/detail/"
                      && request.Method == HttpMethod.Post, "Articles must use the unsigned detail endpoint.");
                var articleQuery = HttpUtility.ParseQueryString(uri.Query);
                var form = HttpUtility.ParseQueryString(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Check(articleQuery["aid"] == "1128" && articleQuery["version_code"] == "400200"
                      && form["keyword"] == ArticleId && form["search_source"] == "long_article"
                      && form["request_source"] == "690" && form["count"] == "1" && form["cursor"] == "0",
                    "Article IDs or the required version parameters were lost.");
                Check(!request.Headers.Contains("Cookie") && !request.Headers.Contains("X-Gorgon"),
                    "Article detail must not require cookies or App signatures.");
                return Reply(request, ArticleResponse(stringContent));
            }));
            using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig { SignServerBaseUrl = "" }, http));
            Check(provider.CanHandle(text), "A complete article share message was not recognized.");
            var media = await provider.ParseAsync(text);
            Check(requests.SequenceEqual(["https://aweme.snssdk.com/aweme/share/carrier/parse/",
                    "https://search5-search-lq.amemv.com/aweme/v1/search/long_article/detail/"]),
                "An article must resolve through the carrier and unsigned article endpoint without a Sign request.");
            Check(media.Kind == ParsedMediaKind.Article && media.MediaId == ArticleId && media.SourceUrl == ShareUrl
                  && media.Title == "文章标题" && media.AuthorName == "文章作者", "Article metadata mapping failed.");
            Check(media.Content.Select(block => block.Kind).SequenceEqual(
                    [MediaContentKind.Heading, MediaContentKind.Text, MediaContentKind.Image, MediaContentKind.Quote])
                  && media.Content[0].Text == "第一节" && media.Content[1].Text == "正文段落。"
                  && media.Content[3].Text == "引用内容", "Article content was lost or reordered.");
            Check(media.Assets.Single() is { Kind: MediaAssetKind.Image, Url: "https://example.com/article.jpg" }
                  && media.CoverUrl == "https://example.com/article.jpg"
                  && media.Attributes["likes"] == "42", "Article images or statistics were lost.");
        }
    }

    private static async Task Article_MusicAndHtmlBreaks_ArePreservedAsync()
    {
        const string share = "3:/ D@h.bn :7pm 09/25 【教你怎么变萌0v0】长按复制打开抖音，即可阅读文章 ※※zypbBB1VPZb9➝➝";
        foreach (var withMusic in new[] { true, false })
        {
            using var http = new HttpClient(new StubHandler(request => Reply(request,
                request.RequestUri!.Host == "aweme.snssdk.com"
                    ? CarrierResponse($"aweme://article/detail?item_id={ArticleId}")
                    : ArticleResponse(withMusic, withMusic, "<br/>\n\n# 第一节\n\n第一行<br>第二行<BR />第三行\n\n![配图](https://example.com/article.jpg)\n\n> 引用<br />续行"))));
            using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig { SignServerBaseUrl = "" }, http));
            var media = await provider.ParseAsync(share);
            Check(media.Kind == ParsedMediaKind.Article && media.Content[0] is { Kind: MediaContentKind.Heading, Text: "第一节" }
                  && media.Content[1].Text.Replace("\r\n", "\n") == "第一行\n第二行\n第三行"
                  && media.Content.All(block => !block.Text.Contains("<br", StringComparison.OrdinalIgnoreCase))
                  && !media.Description!.Contains("<br", StringComparison.OrdinalIgnoreCase),
                "HTML break tags must become line breaks without creating a leading text block or losing article content.");
            Check(media.Assets.Count(asset => asset.Kind == MediaAssetKind.Image) == 1
                  && media.Assets.Count(asset => asset.Kind == MediaAssetKind.Audio) == (withMusic ? 1 : 0),
                "Article audio must coexist with its images, and an article without music must remain silent.");
            if (withMusic)
            {
                var audio = media.Assets.Single(asset => asset.Kind == MediaAssetKind.Audio);
                Check(media.MusicUrl == "https://example.com/music.mp3" && audio.Url == media.MusicUrl
                      && audio.Label == "cute robot" && audio.CacheKey == $"douyin:{ArticleId}:article-music"
                      && audio.RequestHeaders!["Referer"] == ShareUrl && media.Attributes["music_author"] == "音乐作者"
                      && media.Attributes["duration_ms"] == "60000", "Article background music metadata or download headers were lost.");
            }
        }
    }

    private static async Task UpstreamRules_AllFormats_UseCoreWithOfficialCarrierAsync()
    {
        const string core = "abcd1234567";
        const string longCore = "abcd1234567ABCDE";
        var cases = new List<(string Text, string Core)>();
        foreach (var marker in new[] { "π", "Ξ", "ω", "Δ", "▽", "Ψ", "À", "α", "Φ", "Ê", "ㄍ", "Ñ", "฿", "Σ", "Ä", "Š", "β", "￠", "Θ", "η" })
            cases.Add(($"{marker}{marker}{core}{marker}{marker}", core));
        cases.AddRange([
            ($"%%{core}%%", core), ($"%%{longCore}%%", longCore),
            ($"##{core}##", core), ($"##{longCore}##", longCore),
            ($"#{core}#", core), ($"#{longCore}#", longCore),
            ($"$${core}$$", core),
            ($"爱{longCore}我", longCore), ($"Э{core}ё", core),
            ($"|{core}|", core), ($"ǚǚ{core}➝➝", core),
            ($"➝➝➝{core}➝➝➝", core),
            ("€abcd€1234567€", core), ("♡abcd★1234567♧", core),
            ("€€abcdЖЖ1234567ЗЗ", core), ($"activity_{core}", core),
            ($"##{core}## 再复制 ππ{core}ππ", core),
        ]);
        foreach (var (text, expectedCore) in cases)
        {
            var calls = 0;
            using var http = new HttpClient(new StubHandler(request =>
            {
                calls++;
                if (calls == 1)
                {
                    var uri = request.RequestUri!;
                    var query = HttpUtility.ParseQueryString(uri.Query);
                    Check(uri.Host == "aweme.snssdk.com" && uri.AbsolutePath == "/aweme/share/carrier/parse/"
                          && query["code_info"] == expectedCore && query["carrier_type"] == "3",
                        "Upstream command formats must submit the extracted core to the official carrier endpoint: " + text);
                    return Reply(request, CarrierResponse($"aweme://article/detail?item_id={ArticleId}"));
                }
                Check(request.RequestUri!.AbsolutePath == "/aweme/v1/search/long_article/detail/",
                    "A resolved command must continue through the existing article parser.");
                return Reply(request, ArticleResponse(false));
            }));
            using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig { SignServerBaseUrl = "" }, http));
            var registry = new ParseProviderRegistry([provider]);
            Check(registry.FindProvider("分享文案 " + text + " 复制打开抖音", isAutoParse: true, out var normalized) == provider,
                "Upstream formats must survive provider routing: " + text);
            var article = await provider.ParseAsync(normalized);
            Check(calls == 2 && article.MediaId == ArticleId && article.Kind == ParsedMediaKind.Article
                  && article.Title == "文章标题" && article.Content[1].Text == "正文段落。",
                "A command core must resolve exactly once, including overlapping patterns and repeated equivalent commands.");
        }
    }

    private static async Task ParseSharePage_ArticleContent_IsRecognizedAsync()
    {
        foreach (var stringContent in new[] { true, false })
        {
            var calls = 0;
            using var http = new HttpClient(new StubHandler(request =>
            {
                calls++;
                Check(request.RequestUri!.AbsoluteUri == ShareUrl, "Direct article links must use their share page.");
                return Reply(request, ArticlePage(stringContent));
            }));
            using var parser = new DouyinParser(new PluginConfig { SignServerBaseUrl = "" }, http);
            var article = await parser.ParseAsync(ShareUrl);
            Check(calls == 1 && article.IsArticle && article.Title == "文章标题" && article.ArticleBlocks.Count == 4,
                "Share page article data must be selected ahead of previews and parsed as an article.");
        }
    }

    private static async Task DirectArticle_LowVersionFilter_FetchesBodyAsync()
    {
        var paths = new List<string>();
        using var http = new HttpClient(new StubHandler(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            if (paths.Count == 1)
                return Reply(request, "<script>window._ROUTER_DATA=" + JsonSerializer.Serialize(new
                {
                    aweme_id = ArticleId, filter_reason = "long_article_low_version", notice = "",
                }) + ";</script>");
            Check(request.Method == HttpMethod.Post
                  && request.RequestUri!.AbsolutePath == "/aweme/v1/search/long_article/detail/",
                "A filtered article link must fetch the article body instead of parsing the notice as media.");
            return Reply(request, ArticleResponse(false));
        }));
        using var parser = new DouyinParser(new PluginConfig { SignServerBaseUrl = "" }, http);
        var article = await parser.ParseAsync(ShareUrl);
        Check(paths.Count == 2 && article.IsArticle && article.AwemeId == ArticleId
              && article.ArticleBlocks.Count == 4 && article.Title == "文章标题",
            "Direct article links must return the same body as article commands.");
    }

    private static async Task ParseShare_VideoSchema_UsesSharePageAsync()
    {
        foreach (var schema in new[] { $"aweme://aweme/detail/{ArticleId}", ShareUrl })
        {
            var calls = 0;
            using var http = new HttpClient(new StubHandler(request =>
            {
                calls++;
                if (calls == 1) return Reply(request, CarrierResponse(schema));
                Check(request.RequestUri!.AbsoluteUri == ShareUrl, "Video IDs must use the same share entry point.");
                return Reply(request, "<script>window._ROUTER_DATA=" + JsonSerializer.Serialize(new
                {
                    aweme_id = ArticleId,
                    article_info = new { },
                    video = new { play_addr = new { url_list = new[] { "https://example.com/video.mp4" } } },
                }) + ";</script>");
            }));
            using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig
            {
                SignServerBaseUrl = "", DouyinFetchComments = false,
            }, http));
            var media = await provider.ParseAsync("ǚfejhi0svxYb9➝");
            Check(calls == 2 && media.Kind == ParsedMediaKind.Video && media.MediaId == ArticleId
                  && media.Assets.Single().Url == "https://example.com/video.mp4", "Ordinary video command parsing regressed.");
        }
    }

    private static async Task ParseShare_InvalidResponse_StopsBeforeSharePageAsync()
    {
        foreach (var (body, status, expected) in new[]
        {
            ("", HttpStatusCode.OK, "空响应"),
            ("{}", HttpStatusCode.BadGateway, "HTTP 502"),
            ("{\"status_code\":100002,\"data\":{\"message\":\"code_info参数不合法\"}}", HttpStatusCode.OK, "code_info参数不合法"),
            ("{\"data\":{}}", HttpStatusCode.OK, "未返回成功状态"),
            (CarrierResponse("aweme://article/detail?item_id=invalid"), HttpStatusCode.OK, "未包含长图文/作品信息"),
            (CarrierResponse("https://example.com/video/" + ArticleId), HttpStatusCode.OK, "未包含长图文/作品信息"),
        })
        {
            var calls = 0;
            using var http = new HttpClient(new StubHandler(request => { calls++; return Reply(request, body, status); }));
            using var parser = new DouyinParser(new PluginConfig { SignServerBaseUrl = "" }, http);
            await ExpectParseErrorAsync(() => parser.ParseAsync(CaronShare), expected);
            Check(calls == 1, "Invalid carrier responses must not trigger page or fallback requests.");
        }
    }

    private static async Task ParseShare_DisabledOrAmbiguous_DoesNotRequestAsync()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected request.")));
        using var provider = new DouyinParseProvider(new DouyinParser(new PluginConfig
        {
            SignServerBaseUrl = "", DouyinParseShareCommandArticle = false,
        }, http));
        await ExpectParseErrorAsync(() => provider.Parser.ParseAsync(CaronShare), "已关闭");
        Check(!provider.CanHandle(CaronShare + " " + ArrowShare) && !provider.CanHandle("ǚǚabcˇ")
              && !provider.CanHandle("➝➝➝abc➝➝➝"), "Ambiguous or mismatched commands must not be accepted.");
        foreach (var text in new[]
        {
            "%%1234567890%%", "%%12345678901234567%%", "##1234567890##", "##12345678901234567##",
            "ΞΞ123456789012ΞΞ", "αα123456789012αα", "€abc€1234567€", "abcd1234567", "##😀😀😀😀😀😀😀😀😀😀😀##",
        })
            Check(!provider.CanHandle(text), "A format or core length outside the upstream rules was accepted: " + text);
    }

    private static async Task ParseShare_ArticleUnavailable_StopsWithoutRetryAsync()
    {
        foreach (var (body, status, expected) in new[]
        {
            ("", HttpStatusCode.OK, "空响应"),
            ("{}", HttpStatusCode.BadGateway, "HTTP 502"),
            ("{\"status_code\":1}", HttpStatusCode.OK, "未返回成功状态"),
            ("{\"status_code\":0,\"business_config\":{\"extra\":{\"long_article_aweme\":null,\"long_article_filter_detail\":{\"filter_reason\":\"status_self_see\",\"detail_msg\":\"因作品权限或已被删除，无法观看\"}}}}",
                HttpStatusCode.OK, "因作品权限或已被删除，无法观看"),
        })
        {
            var calls = 0;
            using var http = new HttpClient(new StubHandler(request =>
            {
                calls++;
                return calls == 1
                    ? Reply(request, CarrierResponse($"aweme://article/detail?item_id={ArticleId}"))
                    : Reply(request, body, status);
            }));
            using var parser = new DouyinParser(new PluginConfig { SignServerBaseUrl = "" }, http);
            await ExpectParseErrorAsync(() => parser.ParseAsync(CaronShare), expected);
            Check(calls == 2, "Unavailable articles must stop without Sign, guest registration, or web detail retries.");
        }
    }

    private static void Article_InvalidContentOrId_IsRejected()
    {
        var parser = new DouyinArticleWorkParser();
        foreach (var (articleId, markdown, expected) in new[]
        {
            ("7580675484447558953", Markdown, "文章 ID 与请求不一致"),
            (ArticleId, "", "正文为空"),
        })
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                aweme_id = ArticleId,
                article_info = new { article_id = articleId, article_content = new { markdown } },
            }));
            try { parser.Parse(document.RootElement, ArticleId, ShareUrl); }
            catch (DouyinParseException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { continue; }
            throw new InvalidOperationException("Invalid article content or ID was accepted.");
        }
    }

    private static object ArticleData(bool stringContent, bool withMusic = false, string? markdown = null)
    {
        object content = new { markdown = markdown ?? Markdown };
        if (stringContent) content = JsonSerializer.Serialize(content);
        return new
        {
            aweme_id = ArticleId, desc = "作品描述", create_time = 1700000000,
            author = new { nickname = "文章作者", uid = "123", follower_count = 100 },
            statistics = new { digg_count = 42, comment_count = 3, collect_count = 4, share_count = 5 },
            music = withMusic ? new { title = "cute robot", author = "音乐作者", duration = 60,
                play_url = new { url_list = new[] { "https://example.com/music.mp3" } } } : null,
            article_info = new { article_id = ArticleId, article_title = "文章标题", article_content = content },
        };
    }

    private static string ArticleResponse(bool stringContent, bool withMusic = false, string? markdown = null) => JsonSerializer.Serialize(new
    {
        status_code = 0,
        business_config = new { extra = new { long_article_aweme = ArticleData(stringContent, withMusic, markdown) } },
    });

    private static string ArticlePage(bool stringContent)
    {
        var data = new
        {
            loaderData = new Dictionary<string, object>
            {
                ["video_(id)/page"] = new
                {
                    preview = new { aweme_id = ArticleId, author = new { nickname = "预览作者" } },
                    videoInfoRes = new { item_list = new[] { ArticleData(stringContent) } },
                },
            },
        };
        return "<script>window._ROUTER_DATA=" + JsonSerializer.Serialize(data) + ";</script>";
    }

    private static string CarrierResponse(string schema) => JsonSerializer.Serialize(new { status_code = 0, data = new { schema } });

    private static async Task ExpectParseErrorAsync(Func<Task<DouyinParseResult>> action, string expected)
    {
        try { await action(); }
        catch (DouyinParseException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected parse error: " + expected);
    }

    private static HttpResponseMessage Reply(HttpRequestMessage request, string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { RequestMessage = request, Content = new StringContent(body) };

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
