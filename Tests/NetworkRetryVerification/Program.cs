using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

foreach (var (url, allowed) in new[]
{
    ("https://2485d7fb.ydycdn.com:58001/video", true),
    ("https://2485d7fb.YDYCDN.COM:58001/video", true),
    ("https://example.com:58001/video", true),
    ("https://other-cdn.example:8443/video", true),
    ("http://other-cdn.example:8080/video", true),
    ("https://2485d7fb.ydycdn.com:58002/video", true),
    ("http://2485d7fb.ydycdn.com:58001/video", true),
    ("https://user:password@2485d7fb.ydycdn.com:58001/video", false),
    ("https://127.0.0.1:58001/video", true),
    ("file:///tmp/video.mp4", false),
    ("ftp://example.com/video", false),
    ("https://example.com/video", true),
})
    if (SafeHttpTransport.IsAllowedUri(new Uri(url)) != allowed)
        throw new Exception("HTTP target URI policy mismatch: " + url);
foreach (var target in new[] { "http://127.0.0.1:8080/", "https://10.0.0.1:58001/", "http://[::1]:8080/" })
{
    try
    {
        if (await SafeHttpTransport.IsPublicHttpTargetAsync(new Uri(target), CancellationToken.None))
            throw new Exception("Private target was accepted: " + target);
    }
    catch (HttpRequestException) { }
}
Console.WriteLine("HTTP/HTTPS targets accept CDN domains and nonstandard ports; private addresses, unsupported schemes and embedded credentials remain rejected.");

var redirectType = typeof(SafeHttpTransport).GetNestedType("SafeRedirectHandler", BindingFlags.NonPublic)!;
var redirectFixture = new CdnRedirectFixture();
using (var redirects = (HttpMessageHandler)Activator.CreateInstance(redirectType,
    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, [redirectFixture], null)!)
using (var client = new HttpClient(redirects))
using (var request = new HttpRequestMessage(HttpMethod.Get, "https://media.example/play"))
{
    request.Headers.TryAddWithoutValidation("Cookie", "sessionid=test");
    request.Headers.TryAddWithoutValidation("Authorization", "Bearer test");
    request.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
    using var response = await client.SendAsync(request);
    if (response.StatusCode != HttpStatusCode.PartialContent || redirectFixture.Calls != 3)
        throw new Exception("HTTP/HTTPS CDN redirects were not followed across nonstandard ports.");
}
Console.WriteLine("HTTPS CDN redirect on port 58001 and subsequent HTTP redirect on port 8080 are followed; cross-origin credentials are stripped and Range is preserved.");

var headersOnlyFixture = new CdnRedirectFixture();
using (var redirects = (HttpMessageHandler)Activator.CreateInstance(redirectType,
    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, [headersOnlyFixture], null)!)
using (var client = new HttpClient(redirects))
using (var request = new HttpRequestMessage(HttpMethod.Get, "https://media.example/play"))
{
    request.Options.Set(SafeHttpTransport.FollowRedirects, false);
    request.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    Check(headersOnlyFixture.Calls == 1 && response.StatusCode == HttpStatusCode.Redirect
          && response.Headers.Location?.AbsoluteUri == "https://other-cdn.example:58001/video",
        "A caller reading Location must receive the first redirect without requesting the target page.");
}
Console.WriteLine("A headers-only redirect request stops after the first Location response.");

await VerifyPlatformProxiesAsync();

static async Task VerifyPlatformProxiesAsync()
{
    using var system = new TcpListener(IPAddress.Loopback, 0);
    using var plugin = new TcpListener(IPAddress.Loopback, 0);
    system.Start();
    plugin.Start();
    static string Address(TcpListener server) => $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
    var config = new PluginConfig { HttpProxy = Address(plugin) };
    foreach (var (id, display, enabled, toggle) in new (string, string, bool, Action<bool>)[]
    {
        ("bilibili-live", "Bilibili 番剧", false, v => config.BilibiliUseProxy = v),
        ("douyin", "抖音 Live Photo", false, v => config.DouyinUseProxy = v),
        ("neteasecloudmusic", "网易云音乐", false, v => config.NetEaseCloudMusicUseProxy = v),
        ("heybox", "小黑盒", false, v => config.HeyboxUseProxy = v),
        ("weixinchannels", "微信视频号", false, v => config.WeixinChannelsUseProxy = v),
        ("youtube", "YouTube", true, v => config.YouTubeUseProxy = v),
        ("x", "X (Twitter)", true, v => config.XUseProxy = v),
    })
    {
        foreach (var name in new[] { id, display })
        {
            Check(config.GetHttpProxy(name) == (enabled ? Address(plugin) : null), $"Wrong proxy default for {name}");
            toggle(!enabled);
            Check(config.GetHttpProxy(name) == (enabled ? null : Address(plugin)), $"Proxy toggle ignored for {name}");
            toggle(enabled);
        }
    }

    var previous = HttpClient.DefaultProxy;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        HttpClient.DefaultProxy = new WebProxy(Address(system));
        using var bili = new HttpClient(SafeHttpTransport.CreatePlatformHandler(config, "bilibili"));
        using var x = new HttpClient(SafeHttpTransport.CreatePlatformHandler(config, "x"));
        async Task ExpectAsync(HttpClient http, TcpListener server)
        {
            var response = http.GetStringAsync("http://8.8.8.8/fixture", timeout.Token);
            using var connection = await server.AcceptTcpClientAsync(timeout.Token);
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            Check((await reader.ReadLineAsync(timeout.Token))!.StartsWith("GET http://8.8.8.8/fixture"), "Unexpected proxy request");
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), timeout.Token);
            Check(await response == "ok", "Missing proxy response");
        }
        await Task.WhenAll(ExpectAsync(bili, system), ExpectAsync(x, plugin));
        config.BilibiliUseProxy = true;
        config.XUseProxy = false;
        await Task.WhenAll(ExpectAsync(bili, plugin), ExpectAsync(x, system));
        config.HttpProxy = "";
        await ExpectAsync(bili, system);
        Check(config.GetHttpProxy("youtube") is null, "Empty proxy should use system settings");
    }
    finally { HttpClient.DefaultProxy = previous; }
    Console.WriteLine("All seven platform proxy switches, concurrent isolation and live route changes passed.");
}

// A trusted local proxy is allowed as a transport endpoint, while private media targets remain blocked.
var previousProxy = HttpClient.DefaultProxy;
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
try
{
    HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
    var proxyServer = Task.Run(async () =>
    {
        var lines = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            var first = await reader.ReadLineAsync(); lines.Add(first!);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            var reply = System.Text.Encoding.ASCII.GetBytes(i == 0
                ? "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"
                : "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(reply);
        }
        return lines;
    });
    using var transport = new HttpClient(SafeHttpTransport.CreateHandler()) { Timeout = TimeSpan.FromSeconds(5) };
    Check(await transport.GetStringAsync("http://8.8.8.8/test") == "ok", "System proxy was ignored.");
    try { await transport.GetAsync("https://8.8.8.8/test"); throw new Exception("Expected fixture CONNECT failure."); }
    catch (HttpRequestException ex) { Check(ex.Message.Contains("502"), "Local proxy tunnel was rejected by IP validation."); }
    var requests = await proxyServer.WaitAsync(TimeSpan.FromSeconds(5));
    Check(requests[0].StartsWith("GET http://8.8.8.8/test") && requests[1].StartsWith("CONNECT 8.8.8.8:443"), "Incorrect proxy routing.");
    try { await transport.GetAsync("http://127.0.0.1/test"); throw new Exception("Private media target reached the proxy."); }
    catch (HttpRequestException ex) { Check(ex.Message.Contains("127.0.0.1") && ex.Message.Contains("rejected_ips="), "Rejected IP/endpoint missing from diagnostics."); }
}
finally { listener.Stop(); HttpClient.DefaultProxy = previousProxy; }
var filter = typeof(SafeHttpTransport).GetMethod("FilterPublicAddresses", BindingFlags.NonPublic | BindingFlags.Static)!;
IPAddress[] Filter(string host, string[] ips, bool proxy) => (IPAddress[])filter.Invoke(null, [host, ips.Select(IPAddress.Parse).ToArray(), proxy])!;
Check(Filter("cdn.example", ["10.0.0.1", "8.8.8.8"], false).Single().ToString() == "8.8.8.8", "One private DNS answer discarded the public answer.");
Check(Filter("cdn.example", ["198.18.0.11", "2001:2::26"], true).Length == 2, "Configured proxy rejected DNS Fake-IP.");
foreach (var (host, proxy) in new[] { ("cdn.example", false), ("198.18.0.11", true) })
{
    try { Filter(host, ["198.18.0.11"], proxy); throw new Exception("Direct/literal Fake-IP was accepted."); }
    catch (TargetInvocationException ex) when (ex.InnerException is HttpRequestException error)
    { Check(error.Message.Contains(host) && error.Message.Contains("198.18.0.11"), "Missing rejected host/IP."); }
}
Console.WriteLine("HTTP system proxy and HTTPS CONNECT are honored; Fake-IP is accepted only for proxied domain DNS; direct/private targets and mixed DNS answers are handled correctly.");

var source = new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "source", Sender = new User("tester"), Channel = new Channel("test", ChannelType.Group), Segments = [] };
foreach (var (retries, failures, expectedCalls, expectedFailures) in new[] { (2, 2, 3, 0), (2, 9, 3, 1), (0, 2, 1, 1) })
{
    var services = DispatchProxy.Create<IProviderHostServices, RetryHost>();
    var provider = new RetryProvider { Failures = failures };
    var handler = new RetryHandler(new ProviderMessageHandlerContext(DispatchProxy.Create<IBotContext, RetryBot>(),
        new PluginConfig { NetworkRetryCount = retries }, provider, services));
    await handler.ParseAndReplyAsync(source, "test");
    var host = (RetryHost)services;
    Check(provider.Calls == expectedCalls, "Incorrect parse retry count.");
    Check(host.Failures == expectedFailures, "Intermediate network failures were reported.");
    Check(host.Faces.SequenceEqual(expectedFailures == 0 ? new[] { "351" } : new[] { "351", "9" }), "Retry sent duplicate/error reactions prematurely.");
    Check(handler.Presentations == (expectedFailures == 0 ? 1 : 0), "Retry duplicated media presentation.");
}
{
    var services = DispatchProxy.Create<IProviderHostServices, RetryHost>();
    var provider = new RetryProvider();
    var handler = new RetryHandler(new ProviderMessageHandlerContext(DispatchProxy.Create<IBotContext, RetryBot>(),
        new PluginConfig { NetworkRetryCount = 2 }, provider, services)) { FailPresentation = true };
    await handler.ParseAndReplyAsync(source, "test");
    Check(provider.Calls == 1 && handler.Presentations == 1, "Network error during sending duplicated a message.");
}
foreach (var error in new Exception[]
{
    new HttpRequestException("403", null, HttpStatusCode.Forbidden),
    new HttpRequestException("bad certificate", new AuthenticationException("certificate validation failed")),
    new HttpRequestException("拒绝连接到非公网或特殊用途 IP 地址。"),
    new IOException("disk error"), new InvalidDataException("unsupported format"), new LoginRequired()
})
{
    var calls = 0;
    try { await NetworkRetry.ExecuteAsync<int>(_ => { calls++; return Task.FromException<int>(error); }, 2); }
    catch (Exception caught) when (ReferenceEquals(error, caught)) { }
    Check(calls == 1, "Non-network/authentication failure was retried.");
}
foreach (var error in new Exception[] { RetryProvider.Reset(), new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable), new TimeoutException(), new TaskCanceledException() })
{
    var calls = 0;
    await NetworkRetry.ExecuteAsync(_ => ++calls == 1 ? Task.FromException<int>(error) : Task.FromResult(1), 1);
    Check(calls == 2, "Transient failure was not retried.");
}
{
    using var cancellation = new CancellationTokenSource();
    var calls = 0;
    var operation = NetworkRetry.ExecuteAsync<int>(_ => { calls++; return Task.FromException<int>(RetryProvider.Reset()); }, 2, cancellation.Token);
    cancellation.Cancel();
    try { await operation; throw new Exception("Cancellation ignored."); }
    catch (OperationCanceledException) { }
    Check(calls == 1, "Cancelled backoff issued another request.");
}
Console.WriteLine("SSL reset, retry counts, exhaustion, timeout/status classification, auth/certificate exclusion, cancellation and no duplicate delivery verified.");

await MediaDownloadRetryVerification.RunAsync();

{
    // Unload disposes every live handler, so no pooled connection keeps the plugin's ConnectCallback alive.
    var live = SafeHttpTransport.CreateSocketsHandler();
    var wrapped = SafeHttpTransport.CreateHandler();
    Check(SafeHttpTransport.DisposeAllHandlers() >= 2, "Unload did not dispose the handlers still alive.");
    await ExpectDisposedAsync(live, "A handler alive at unload was not disposed.");
    await ExpectDisposedAsync(wrapped, "A wrapped handler alive at unload was not disposed.");
    await ExpectDisposedAsync(SafeHttpTransport.CreateSocketsHandler(), "A handler created during unload was not disposed.");
    GC.KeepAlive(live);
    GC.KeepAlive(wrapped);

    SafeHttpTransport.ReopenHandlers();
    using var reopened = new HttpClient(SafeHttpTransport.CreateSocketsHandler());
    try { await reopened.GetAsync("http://127.0.0.1:9/"); }
    catch (HttpRequestException) { /* Private target rejected or refused: the handler itself works. */ }
}
Console.WriteLine("Unload disposes live and late HTTP handlers; a new load can create them again.");

static async Task ExpectDisposedAsync(HttpMessageHandler handler, string failure)
{
    try
    {
        using var client = new HttpClient(handler, disposeHandler: false);
        await client.GetAsync("http://127.0.0.1:9/");
    }
    catch (ObjectDisposedException) { return; }
    catch (HttpRequestException) { }
    throw new Exception(failure);
}

static void Check(bool condition, string text) { if (!condition) throw new Exception(text); }
sealed class LoginRequired : Exception, IProviderClassifiedException { public ProviderFailureKind FailureKind => ProviderFailureKind.AuthenticationRequired; }
sealed class RetryProvider : IParseProvider
{
    public int Calls;
    public int Failures;
    public string Id => "douyin";
    public string Name => "抖音";
    public bool CanHandle(string text) => true;
    public Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Calls <= Failures ? Task.FromException<ParsedMedia>(Reset())
            : Task.FromResult(new ParsedMedia { ProviderId = Id, ProviderName = Name, MediaId = "test" });
    }
    public static Exception Reset() => new HttpRequestException("The SSL connection could not be established",
        new IOException("Connection reset by peer", new SocketException((int)SocketError.ConnectionReset)));
}
sealed class RetryHandler(ProviderMessageHandlerContext context) : ProviderMessageHandlerBase(context)
{
    public int Presentations;
    public bool FailPresentation;
    public override string ProviderId => "douyin";
    protected override Task PresentAsync(MessageEvent message, ParsedMedia media, bool silentProviderMismatch, CancellationToken cancellationToken)
    {
        Presentations++;
        return FailPresentation ? Task.FromException(RetryProvider.Reset()) : Task.CompletedTask;
    }
}
public class RetryHost : DispatchProxy
{
    public int Failures;
    public List<string> Faces = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "ReactAsync") Faces.Add((string)args![1]!);
        else if (method.Name == "ReportFailureAsync") Failures++;
        else throw new Exception("Unexpected operation: " + method.Name);
        return Task.CompletedTask;
    }
}
public class RetryBot : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => throw new NotSupportedException();
}

internal sealed class CdnRedirectFixture : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var expected = Calls switch
        {
            0 => "https://media.example/play",
            1 => "https://other-cdn.example:58001/video",
            _ => "http://third-cdn.example:8080/video",
        };
        if (request.RequestUri!.AbsoluteUri != expected) throw new Exception("Unexpected redirect target.");
        if (Calls > 0 && (request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization")))
            throw new Exception("Credentials leaked to another CDN origin.");
        if (request.Headers.Range?.ToString() != "bytes=0-0") throw new Exception("Redirect lost the byte range.");
        Calls++;
        var response = new HttpResponseMessage(Calls < 3 ? HttpStatusCode.Redirect : HttpStatusCode.PartialContent)
        { Content = new ByteArrayContent([1]), RequestMessage = request };
        if (Calls < 3) response.Headers.Location = new Uri(Calls == 1
            ? "https://other-cdn.example:58001/video" : "http://third-cdn.example:8080/video");
        return Task.FromResult(response);
    }
}
