using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class MediaDownloadRetryVerification
{
    public static async Task RunAsync()
    {
        var runtime = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!;
        var factory = runtime.GetProperty("TemporaryDirectoryFactory")!;
        var previousFactory = factory.GetValue(null);
        var root = Directory.CreateTempSubdirectory("myparser-retry-").FullName;
        factory.SetValue(null, (Func<TemporaryDirectory>)(() =>
        {
            var path = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
            return new TemporaryDirectory(path, DateTimeOffset.UtcNow.AddHours(1));
        }));
        try
        {
            await VerifyTransferAsync(supportsRange: true, retries: 1, expectSuccess: true);
            await VerifyTransferAsync(supportsRange: true, retries: 0, expectSuccess: false);
            await VerifyTransferAsync(supportsRange: false, retries: 1, expectSuccess: false);
            Console.WriteLine("Media download budget verified: resume from missing bytes; no replay without ranges or with retries disabled.");
        }
        finally
        {
            factory.SetValue(null, previousFactory);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyTransferAsync(bool supportsRange, int retries, bool expectSuccess)
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var proxyAddress = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}";
        var starts = new List<int>();
        var bytes = new byte[64 * 1024];
        new Random(42).NextBytes(bytes);
        var server = RespondAsync(proxy, supportsRange, bytes, starts, timeout.Token);
        var config = new PluginConfig
        {
            BilibiliUseProxy = true, HttpProxy = proxyAddress, MediaDownloadRetryCount = retries, LogDownloadProgress = false,
        };
        var request = new ProviderAudioDownloadRequest("bilibili", "Bilibili", "test", Guid.NewGuid().ToString("N"),
            "http://8.8.8.8/test-audio", "", "audio", "mp3", (method, url, range) =>
            {
                var message = new HttpRequestMessage(method, url);
                if (range is not null) message.Headers.TryAddWithoutValidation("Range", range);
                return message;
            });
        var serviceType = typeof(MyParserPlugin).Assembly.GetType("Shirobot.Plugin.MyParser.Downloading.ProviderDownloadService", true)!;
        var service = Activator.CreateInstance(serviceType)!;
        var download = (Task<(string FileUri, string LocalPath)>)serviceType.GetMethod("DownloadProviderAudioAsync")!
            .Invoke(service, [config, request, timeout.Token])!;
        var succeeded = false;
        try
        {
            var result = await download;
            succeeded = (await File.ReadAllBytesAsync(result.LocalPath, timeout.Token)).SequenceEqual(bytes);
        }
        catch (HttpRequestException) when (!expectSuccess) { }
        finally
        {
            await timeout.CancelAsync();
            await server;
        }

        if (succeeded != expectSuccess || !starts.SequenceEqual(expectSuccess ? [0, bytes.Length / 2] : new[] { 0 }))
            throw new Exception($"Unexpected download attempts: ranged={supportsRange}, retry={retries}, offsets=[{string.Join(", ", starts)}].");
    }

    private static async Task RespondAsync(TcpListener proxy, bool supportsRange, byte[] bytes, List<int> starts, CancellationToken token)
    {
        try
        {
            while (true)
            {
                using var connection = await proxy.AcceptTcpClientAsync(token);
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                await reader.ReadLineAsync(token);
                string? range = null;
                while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                    if (header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                        range = header["Range: bytes=".Length..];

                var isProbe = range == "0-0";
                var start = supportsRange && range is not null ? int.Parse(range.Split('-')[0]) : 0;
                var end = isProbe && supportsRange ? 0 : bytes.Length - 1;
                var length = end - start + 1;
                var status = supportsRange ? "206 Partial Content" : "200 OK";
                var contentRange = supportsRange ? $"Content-Range: bytes {start}-{end}/{bytes.Length}\r\n" : "";
                var response = $"HTTP/1.1 {status}\r\nContent-Type: application/octet-stream\r\nAccept-Ranges: bytes\r\nETag: \"audio\"\r\n{contentRange}Content-Length: {length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
                if (!isProbe)
                {
                    starts.Add(start);
                    if (starts.Count == 1) length /= 2;
                }
                await stream.WriteAsync(bytes.AsMemory(start, length), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (token.IsCancellationRequested) { }
    }
}
