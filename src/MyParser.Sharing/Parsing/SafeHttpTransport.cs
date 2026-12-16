using System.Net;
using System.Net.Sockets;
using Shirobot.Plugin.MyParser.Utility;

namespace Shirobot.Plugin.MyParser.Parsing;

/// <summary>HTTP transport that validates direct targets and respects the explicitly configured system proxy.</summary>
public static class SafeHttpTransport
{
    private static readonly HttpRequestOptionsKey<string> ConnectionDescription = new("MyParser.ConnectionDescription");
    public static readonly HttpRequestOptionsKey<bool> FollowRedirects = new("MyParser.FollowRedirects");

    public const int MaximumBufferedRedirectBodyBytes = 8 * 1024 * 1024;

    public static HttpMessageHandler CreatePlatformHandler(PluginConfig config, string platform, CookieContainer? cookies = null)
        => CreateRedirectHandler(CreateSocketsHandler(cookieContainer: cookies, proxy: new PlatformProxy(config, platform)));

    // 解析器长期复用 HttpClient。每次选路时读取热更新后的开关与地址，不改进程全局代理。
    public sealed class PlatformProxy(PluginConfig config, string platform) : IWebProxy
    {
        private IWebProxy Current => HttpProxySettings.Create(config.GetHttpProxy(platform)) ?? HttpClient.DefaultProxy;
        public Uri? GetProxy(Uri destination) => Current.GetProxy(destination);
        public bool IsBypassed(Uri host) => Current.IsBypassed(host);
        public ICredentials? Credentials { get; set; }
    }

    public static HttpMessageHandler CreateHandler(
        DecompressionMethods automaticDecompression = DecompressionMethods.All,
        CookieContainer? cookieContainer = null)
    {
        return CreateRedirectHandler(CreateSocketsHandler(automaticDecompression, cookieContainer));
    }

    public static SocketsHttpHandler CreateSocketsHandler(
        DecompressionMethods automaticDecompression = DecompressionMethods.All,
        CookieContainer? cookieContainer = null,
        IWebProxy? proxy = null)
    {
        proxy ??= HttpClient.DefaultProxy;
        return Register(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            MaxAutomaticRedirections = UrlRedirectResolver.MaximumRedirects,
            AutomaticDecompression = automaticDecompression,
            UseProxy = true,
            Proxy = proxy,
            UseCookies = cookieContainer is not null,
            CookieContainer = cookieContainer ?? new CookieContainer(),
            ConnectCallback = (context, token) => ConnectToValidatedAddressAsync(context, proxy, token),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        });
    }

    // Every handler this transport created that may still be alive. A pooled keep-alive connection stays registered
    // with the process-wide socket engine and keeps its pool's settings, ConnectCallback included, reachable; that
    // callback is plugin code, so one open connection keeps the whole plugin assembly from unloading.
    private static readonly Lock HandlersLock = new();
    private static readonly List<WeakReference<SocketsHttpHandler>> Handlers = [];
    private static bool _handlersClosed;

    private static SocketsHttpHandler Register(SocketsHttpHandler handler)
    {
        lock (HandlersLock)
        {
            if (_handlersClosed)
            {
                // Created while the plugin unloads: it must not open a connection that outlives the unload.
                handler.Dispose();
                return handler;
            }

            // Short-lived handlers (per request or per download) are dropped once collected.
            if (Handlers.Count >= 64) Handlers.RemoveAll(reference => !reference.TryGetTarget(out _));
            Handlers.Add(new WeakReference<SocketsHttpHandler>(handler));
        }

        return handler;
    }

    /// <summary>
    /// Disposes every handler still alive, which closes their pooled connections, so the plugin assembly can unload.
    /// Call it once the plugin's code has stopped; handlers created afterwards are disposed immediately.
    /// </summary>
    public static int DisposeAllHandlers()
    {
        SocketsHttpHandler[] handlers;
        lock (HandlersLock)
        {
            _handlersClosed = true;
            handlers = [.. Handlers.Select(reference => reference.TryGetTarget(out var handler) ? handler : null).OfType<SocketsHttpHandler>()];
            Handlers.Clear();
        }

        foreach (var handler in handlers) handler.Dispose();
        return handlers.Length;
    }

    /// <summary>Accepts new handlers again after <see cref="DisposeAllHandlers"/>, for a load in the same process.</summary>
    public static void ReopenHandlers()
    {
        lock (HandlersLock) _handlersClosed = false;
    }

    public static HttpMessageHandler CreateRedirectHandler(SocketsHttpHandler innerHandler) =>
        new SafeRedirectHandler(innerHandler);

    public static bool IsAllowedUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        return true;
    }

    public static async Task<bool> IsPublicHttpTargetAsync(Uri uri, CancellationToken cancellationToken, IWebProxy? proxy = null)
    {
        if (!IsAllowedUri(uri)) return false;
        var addresses = await ResolvePublicAddressesAsync(uri.DnsSafeHost, cancellationToken, GetConfiguredProxy(uri, proxy ?? HttpClient.DefaultProxy) is not null).ConfigureAwait(false);
        return addresses.Length > 0;
    }

    private static async ValueTask<Stream> ConnectToValidatedAddressAsync(
        SocketsHttpConnectionContext context, IWebProxy proxy,
        CancellationToken cancellationToken)
    {
        var requestUri = context.InitialRequestMessage.RequestUri;
        var endpoint = context.DnsEndPoint;
        // .NET's HTTPS proxy tunnel uses a CONNECT request addressed to the proxy;
        // the destination authority is in Host. Never treat the local proxy as the media target.
        if (context.InitialRequestMessage.Method == HttpMethod.Connect)
        {
            var authority = context.InitialRequestMessage.Headers.Host;
            if (authority is null || !Uri.TryCreate("https://" + authority + "/", UriKind.Absolute, out requestUri))
                throw new HttpRequestException("HTTP 代理隧道缺少有效目标地址。");
        }
        if (!IsAllowedUri(requestUri)) throw new HttpRequestException("出站 HTTP 请求的目标地址无效。");
        var configuredProxy = GetConfiguredProxy(requestUri!, proxy);
        bool viaProxy = configuredProxy is not null && configuredProxy.Port == endpoint.Port
                        && SameHost(configuredProxy.DnsSafeHost, endpoint.Host);
        IPAddress[] addresses;
        if (viaProxy)
        {
            // The proxy is trusted only because it was configured by the local user, not by a redirect.
            // Permit DNS Fake-IP for domain names here; the proxy resolves the actual destination.
            await ResolvePublicAddressesAsync(requestUri!.DnsSafeHost, cancellationToken, true).ConfigureAwait(false);
            addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (requestUri!.Port != endpoint.Port || !SameHost(requestUri.DnsSafeHost, endpoint.Host))
                throw new HttpRequestException($"出站 HTTP 连接目标不匹配: host={requestUri.DnsSafeHost}, endpoint={endpoint.Host}:{endpoint.Port}。");
            addresses = await ResolvePublicAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        }
        SocketException? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken).ConfigureAwait(false);
                context.InitialRequestMessage.Options.Set(ConnectionDescription,
                    $"route={(viaProxy ? "proxy" : "direct")}, connected_ip={address}, port={endpoint.Port}");
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                lastError = ex;
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException($"无法连接到{(viaProxy ? "代理" : "公网目标")}: host={endpoint.Host}, port={endpoint.Port}, ips={string.Join(",", addresses.Select(address => address.ToString()))}。", lastError);
    }

    private static Uri? GetConfiguredProxy(Uri target, IWebProxy proxy)
    {
        if (proxy.IsBypassed(target)) return null;
        var address = proxy.GetProxy(target);
        return address is not null && address != target ? address : null;
    }

    private static async Task<IPAddress[]> ResolvePublicAddressesAsync(string host, CancellationToken cancellationToken,
        bool allowProxyFakeIp = false)
    {
        var addresses = IPAddress.TryParse(host, out var literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        return FilterPublicAddresses(host, addresses, allowProxyFakeIp);
    }

    private static IPAddress[] FilterPublicAddresses(string host, IPAddress[] addresses, bool allowProxyFakeIp)
    {
        bool isDomainName = !IPAddress.TryParse(host, out _);
        var accepted = addresses.Where(address => IsPublicAddress(address)
            || allowProxyFakeIp && isDomainName && IsProxyFakeAddress(address)).ToArray();
        if (accepted.Length == 0)
        {
            var ips = addresses.Length == 0 ? "none" : string.Join(",", addresses.Select(address => address.ToString()));
            var hint = addresses.Any(IsProxyFakeAddress) ? "；检测到 Fake-IP，请检查系统代理或 TUN/DNS 配置" : "";
            throw new HttpRequestException($"拒绝连接到非公网或特殊用途 IP 地址: host={host}, rejected_ips={ips}{hint}。");
        }
        // One private/special DNS answer must not discard other usable public answers.
        return accepted;
    }

    private static bool IsProxyFakeAddress(IPAddress address)
    {
        var bytes = NormalizeAddress(address).GetAddressBytes();
        return bytes.Length == 4 ? bytes[0] == 198 && bytes[1] is 18 or 19
            : bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0 && bytes[3] == 2
              && bytes.Skip(4).Take(2).All(value => value == 0); // 2001:2::/48
    }

    private static bool SameHost(string requestHost, string endpointHost)
    {
        if (IPAddress.TryParse(requestHost, out var requestAddress)
            && IPAddress.TryParse(endpointHost, out var endpointAddress))
        {
            return NormalizeAddress(requestAddress).Equals(NormalizeAddress(endpointAddress));
        }

        return string.Equals(requestHost.TrimEnd('.'), endpointHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsPublicAddress(IPAddress address)
    {
        address = NormalizeAddress(address);
        if (IPAddress.IsLoopback(address)) return false;

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            var isGlobalUnicast = (bytes[0] & 0xE0) == 0x20; // 2000::/3
            var isSixToFour = bytes[0] == 0x20 && bytes[1] == 0x02;
            var isTeredo = bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0 && bytes[3] == 0;
            var isOrchid = bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0 && (bytes[3] & 0xF0) == 0x20;
            var isDocumentation = bytes[0] == 0x20 && bytes[1] == 0x01
                                  && bytes[2] == 0x0D && bytes[3] == 0xB8;
            return isGlobalUnicast && !IsProxyFakeAddress(address) && !isSixToFour && !isTeredo && !isOrchid && !isDocumentation
                   && !address.IsIPv6LinkLocal
                   && !address.IsIPv6SiteLocal
                   && !address.IsIPv6UniqueLocal
                   && !address.IsIPv6Multicast
                   && !address.Equals(IPAddress.IPv6Any);
        }

        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var ipv4 = address.GetAddressBytes();
        var a = ipv4[0];
        var b = ipv4[1];
        var c = ipv4[2];
        return a != 0 && a != 10 && a != 127 && a < 224
               && !(a == 169 && b == 254)
               && !(a == 172 && b is >= 16 and <= 31)
               && !(a == 192 && b == 168)
               && !(a == 100 && b is >= 64 and <= 127)
               && !(a == 192 && b == 0 && c == 0)
               && !(a == 192 && b == 0 && c == 2)
               && !(a == 192 && b == 88 && c == 99)
               && !(a == 198 && b is 18 or 19)
               && !(a == 198 && b == 51 && c == 100)
               && !(a == 203 && b == 0 && c == 113);
    }

    private sealed class SafeRedirectHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        private static readonly HashSet<HttpStatusCode> RedirectStatusCodes =
        [
            HttpStatusCode.MultipleChoices,
            HttpStatusCode.MovedPermanently,
            HttpStatusCode.Redirect,
            HttpStatusCode.SeeOther,
            HttpStatusCode.TemporaryRedirect,
            HttpStatusCode.PermanentRedirect,
        ];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!IsAllowedUri(request.RequestUri))
            {
                throw new HttpRequestException("拒绝发送到无效或非 HTTP(S) 的 URL。");
            }

            var originalContent = await BufferContentAsync(request.Content, cancellationToken).ConfigureAwait(false);
            var contentHeaders = GetContentHeaders(request.Content);
            var currentHasContent = request.Content is not null;
            var currentRequest = request;
            var ownsCurrentRequest = false;
            var redirectCount = 0;
            HttpResponseMessage? response = null;
            try
            {
                while (true)
                {
                    var selectedProxy = GetConfiguredProxy(currentRequest.RequestUri!, (InnerHandler as SocketsHttpHandler)?.Proxy ?? HttpClient.DefaultProxy);
                    if (selectedProxy is not null)
                        currentRequest.Options.Set(ConnectionDescription,
                            $"route=proxy, proxy_host={selectedProxy.DnsSafeHost}, proxy_port={selectedProxy.Port}");
                    response = await base.SendAsync(currentRequest, cancellationToken).ConfigureAwait(false);
                    if ((request.Options.TryGetValue(FollowRedirects, out var followRedirects) && !followRedirects)
                        || !RedirectStatusCodes.Contains(response.StatusCode) || response.Headers.Location is null)
                    {
                        return response;
                    }

                    if (redirectCount >= UrlRedirectResolver.MaximumRedirects)
                    {
                        throw new HttpRequestException($"HTTP 重定向超过 {UrlRedirectResolver.MaximumRedirects} 跳限制。");
                    }

                    var currentUri = currentRequest.RequestUri!;
                    var nextUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentUri, response.Headers.Location);
                    if (!IsAllowedUri(nextUri))
                    {
                        throw new HttpRequestException("拒绝无效 HTTP 重定向地址。");
                    }

                    var statusCode = response.StatusCode;
                    var nextMethod = GetRedirectMethod(currentRequest.Method, statusCode);
                    var dropContent = nextMethod == HttpMethod.Get && nextMethod != currentRequest.Method;
                    var preserveContent = currentHasContent && !dropContent;
                    var crossOrigin = !IsSameOrigin(currentUri, nextUri);
                    var nextRequest = CloneRequest(
                        currentRequest,
                        nextUri,
                        nextMethod,
                        preserveContent ? originalContent : null,
                        preserveContent ? contentHeaders : [],
                        crossOrigin);

                    response.Dispose();
                    response = null;
                    if (ownsCurrentRequest) currentRequest.Dispose();
                    currentRequest = nextRequest;
                    ownsCurrentRequest = true;
                    currentHasContent = preserveContent;
                    redirectCount++;
                }
            }
            catch (HttpRequestException ex)
            {
                response?.Dispose();
                var uri = currentRequest.RequestUri!;
                var endpoint = $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}{uri.AbsolutePath}";
                var connection = currentRequest.Options.TryGetValue(ConnectionDescription, out var description)
                    ? ", " + description : "";
                if (ownsCurrentRequest) currentRequest.Dispose();
                throw new HttpRequestException(ex.HttpRequestError,
                    $"HTTP 请求失败: endpoint={endpoint}{connection}, error={ex.Message}", ex, ex.StatusCode);
            }
            catch
            {
                response?.Dispose();
                if (ownsCurrentRequest) currentRequest.Dispose();
                throw;
            }
        }

        private static async Task<byte[]?> BufferContentAsync(HttpContent? content, CancellationToken cancellationToken)
        {
            if (content is null) return null;
            if (content.Headers.ContentLength is > MaximumBufferedRedirectBodyBytes)
            {
                throw new HttpRequestException("拒绝重定向超大 HTTP 请求体。");
            }

            var bytes = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length > MaximumBufferedRedirectBodyBytes)
            {
                throw new HttpRequestException("拒绝重定向超大 HTTP 请求体。");
            }

            return bytes;
        }

        private static Dictionary<string, string[]> GetContentHeaders(HttpContent? content) => content is null
            ? []
            : content.Headers
                .Where(pair => !pair.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                               && !pair.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.OrdinalIgnoreCase);

        private static HttpRequestMessage CloneRequest(
            HttpRequestMessage source,
            Uri uri,
            HttpMethod method,
            byte[]? contentBytes,
            IReadOnlyDictionary<string, string[]> contentHeaders,
            bool crossOrigin)
        {
            var clone = new HttpRequestMessage(method, uri)
            {
                Version = source.Version,
                VersionPolicy = source.VersionPolicy,
            };
            foreach (var header in source.Headers)
            {
                if (IsHopByHopHeader(header.Key)) continue;
                if (crossOrigin && IsSensitiveHeader(header.Key)) continue;
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            foreach (var option in source.Options)
            {
                clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
            }

            if (contentBytes is not null)
            {
                clone.Content = new ByteArrayContent(contentBytes);
                foreach (var header in contentHeaders)
                    clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            return clone;
        }

        private static bool IsSensitiveHeader(string name) =>
            name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Origin", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Referer", StringComparison.OrdinalIgnoreCase);

        private static bool IsHopByHopHeader(string name) =>
            name.Equals("Host", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
            || name.Equals("TE", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Trailer", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Expect", StringComparison.OrdinalIgnoreCase);

        private static bool IsSameOrigin(Uri left, Uri right) =>
            string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
            && left.Port == right.Port
            && string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase);

        private static HttpMethod GetRedirectMethod(HttpMethod method, HttpStatusCode statusCode)
        {
            if (statusCode == HttpStatusCode.SeeOther && method != HttpMethod.Head) return HttpMethod.Get;
            if ((statusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect) && method == HttpMethod.Post)
                return HttpMethod.Get;
            return method;
        }
    }
}
