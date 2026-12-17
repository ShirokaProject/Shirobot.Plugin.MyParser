using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using System.Collections.Concurrent;

namespace Shirobot.Plugin.MyParser;

internal static class MyParserRuntime
{
    private static readonly ConcurrentDictionary<string, DownloadCacheEntry> VideoDownloadCache = new(StringComparer.OrdinalIgnoreCase);
    private static Timer? CacheExpiryTimer;
    private static readonly Lock BackgroundLock = new();
    private static CancellationTokenSource BackgroundCancellation = new();

    public static string DouyinCookie { get; set; } = string.Empty;

    public static string BilibiliCookie { get; set; } = string.Empty;

    public static string NetEaseCloudMusicCookie { get; set; } = string.Empty;

    public static string HeyboxCookie { get; set; } = string.Empty;

    public static string WeixinChannelsYuanbaoCookie { get; set; } = string.Empty;

    // Every operation gets a fresh host-owned directory; retention starts at creation.
    public static Func<TemporaryDirectory>? TemporaryDirectoryFactory { get; set; }
    private static readonly ConcurrentDictionary<string, DateTimeOffset> TemporaryDirectories = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static string CreateTempDirectory()
    {
        var temporary = TemporaryDirectoryFactory?.Invoke()
            ?? throw new InvalidOperationException("宿主临时目录服务尚未初始化。");
        var path = Path.GetFullPath(temporary.Path);
        TemporaryDirectories[Path.TrimEndingDirectorySeparator(path)] = temporary.ExpiresAt;
        return path;
    }

    public static void ForgetTemporaryDirectory(string path) =>
        TemporaryDirectories.TryRemove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), out _);

    public static bool IsTemporaryFile(string path)
    {
        // Look up ancestors without allocating one prefix string per active download directory.
        var directories = TemporaryDirectories.GetAlternateLookup<ReadOnlySpan<char>>();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path).AsSpan());
        var now = DateTimeOffset.UtcNow;
        while (!directory.IsEmpty)
        {
            if (directories.TryGetValue(directory, out var expiresAt) && expiresAt > now) return true;
            directory = Path.GetDirectoryName(directory);
        }
        return false;
    }

    public static CancellationToken BackgroundCancellationToken
    {
        get
        {
            lock (BackgroundLock)
            {
                return BackgroundCancellation.Token;
            }
        }
    }

    public static void ResetForLoad()
    {
        SafeHttpTransport.ReopenHandlers();
        lock (BackgroundLock)
        {
            CacheExpiryTimer ??= new Timer(_ => PruneCaches(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            if (BackgroundCancellation.IsCancellationRequested)
            {
                BackgroundCancellation.Dispose();
                BackgroundCancellation = new CancellationTokenSource();
            }
        }
    }

    public static void BeginUnload()
    {
        lock (BackgroundLock)
        {
            CacheExpiryTimer?.Dispose();
            CacheExpiryTimer = null;
            BackgroundCancellation.Cancel();
        }

        DiagnosticLog.Configure(null);
        TemporaryDirectoryFactory = null;
        TemporaryDirectories.Clear();
        VideoDownloadCache.Clear();
        RemoteImageCache.Clear();
        DouyinCookie = string.Empty;
        BilibiliCookie = string.Empty;
        NetEaseCloudMusicCookie = string.Empty;
        HeyboxCookie = string.Empty;
        WeixinChannelsYuanbaoCookie = string.Empty;
    }

    private sealed class DownloadCacheEntry
    {
        private readonly Lock _gate = new();
        private Task<(string FileUri, string LocalPath)>? _download;
        private CancellationTokenSource? _cancellation;
        private int _waiters;
        private bool _abandoned;
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public Task<(string FileUri, string LocalPath)>? Download { get { lock (_gate) return _download; } }

        public bool TryJoin(Func<CancellationToken, Task<(string FileUri, string LocalPath)>> factory,
            out Task<(string FileUri, string LocalPath)> download)
        {
            var backgroundToken = BackgroundCancellationToken;
            lock (_gate)
            {
                if (_abandoned) { download = null!; return false; }
                _waiters++;
                if (_download is null)
                {
                    _cancellation = CancellationTokenSource.CreateLinkedTokenSource(backgroundToken);
                    // Cache only the result, not the factory's request and captured media graph.
                    _download = RunAsync(factory, _cancellation.Token);
                }
                download = _download;
                return true;
            }
        }

        private async Task<(string FileUri, string LocalPath)> RunAsync(
            Func<CancellationToken, Task<(string FileUri, string LocalPath)>> factory, CancellationToken token)
        {
            try { return await factory(token).ConfigureAwait(false); }
            finally
            {
                lock (_gate)
                {
                    _cancellation?.Dispose();
                    _cancellation = null;
                }
            }
        }

        public async ValueTask<bool> ReleaseAsync()
        {
            CancellationTokenSource? cancellation = null;
            bool abandoned;
            lock (_gate)
            {
                // A withdrawal stops this request's wait immediately. Other requests can still need the same file.
                if (--_waiters == 0 && _download is { IsCompleted: false })
                {
                    _abandoned = true;
                    cancellation = _cancellation;
                    _cancellation = null;
                }
                abandoned = _abandoned;
            }
            if (cancellation is not null)
            {
                try { await cancellation.CancelAsync().ConfigureAwait(false); }
                finally { cancellation.Dispose(); }
            }
            return abandoned;
        }
    }

    private static void PruneCaches()
    {
        var now = DateTimeOffset.UtcNow;
        RemoteImageCache.Trim(now);
        foreach (var entry in TemporaryDirectories)
            if (entry.Value <= now) TemporaryDirectories.TryRemove(entry);
        var completed = VideoDownloadCache.Where(entry => entry.Value.Download is { IsCompleted: true }).ToArray();
        foreach (var entry in completed.OrderBy(entry => entry.Value.CreatedAt))
        {
            var task = entry.Value.Download!;
            if (!task.IsCompletedSuccessfully || !File.Exists(task.Result.LocalPath)
                || entry.Value.CreatedAt <= now.AddHours(-6)
                || VideoDownloadCache.Count > 512)
            {
                VideoDownloadCache.TryRemove(entry);
            }
        }
    }

    public static async Task<(string FileUri, string LocalPath)> GetOrAddVideoDownloadAsync(
        string cacheKey,
        Func<CancellationToken, Task<(string FileUri, string LocalPath)>> factory,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lazy = VideoDownloadCache.GetOrAdd(cacheKey, static _ => new DownloadCacheEntry());

            if (!lazy.TryJoin(factory, out var download))
            {
                VideoDownloadCache.TryRemove(new KeyValuePair<string, DownloadCacheEntry>(cacheKey, lazy));
                continue;
            }
            try
            {
                var result = await download.WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(result.LocalPath))
                {
                    if (VideoDownloadCache.Count > 512) PruneCaches();
                    return result;
                }

                VideoDownloadCache.TryRemove(new KeyValuePair<string, DownloadCacheEntry>(cacheKey, lazy));
            }
            catch
            {
                if (download.IsCanceled || download.IsFaulted)
                    VideoDownloadCache.TryRemove(new KeyValuePair<string, DownloadCacheEntry>(cacheKey, lazy));
                throw;
            }
            finally
            {
                if (await lazy.ReleaseAsync().ConfigureAwait(false))
                {
                    VideoDownloadCache.TryRemove(new KeyValuePair<string, DownloadCacheEntry>(cacheKey, lazy));
                    // The final request owns shutdown too: do not leave download work behind when unloading the plugin.
                    try { await download.ConfigureAwait(false); }
                    catch (Exception) { /* Preserve the withdrawing request's cancellation or original failure. */ }
                }
            }
        }
    }
}
