namespace Shirobot.Plugin.MyParser;

// File URIs are small, but a single Base64 URI can occupy tens of MiB on the managed heap.
internal static class RemoteImageCache
{
    private const int MaxEntries = 256;
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private static readonly Lock Gate = new();
    private static readonly OrderedDictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static long _bytes;

    internal readonly record struct Entry(string Uri, string? LocalPath, long ContentLength, DateTimeOffset ExpiresAt, long Bytes);

    internal static bool TryGet(string key, out Entry entry)
    {
        lock (Gate)
            return Entries.TryGetValue(key, out entry) && entry.ExpiresAt > DateTimeOffset.UtcNow;
    }

    internal static void Store(string key, string uri, string? path, long contentLength)
    {
        var bytes = ((long)key.Length + uri.Length + (path?.Length ?? 0)) * sizeof(char);
        lock (Gate)
        {
            if (Entries.Remove(key, out var previous)) _bytes -= previous.Bytes;
            if (bytes > MaxBytes) return;
            var now = DateTimeOffset.UtcNow;
            Entries.Add(key, new Entry(uri, path, contentLength, now + Lifetime, bytes));
            _bytes += bytes;
            TrimLocked(now);
        }
    }

    internal static void Trim(DateTimeOffset now)
    {
        lock (Gate) TrimLocked(now);
    }

    private static void TrimLocked(DateTimeOffset now)
    {
        while (Entries.Count > 0)
        {
            var oldest = Entries.GetAt(0).Value;
            if (Entries.Count <= MaxEntries && _bytes <= MaxBytes && oldest.ExpiresAt > now) break;
            _bytes -= oldest.Bytes;
            Entries.RemoveAt(0);
        }
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear();
            _bytes = 0;
        }
    }
}
