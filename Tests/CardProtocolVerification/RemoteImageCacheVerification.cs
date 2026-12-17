using System.Reflection;
using Shirobot.Plugin.MyParser;

internal static class RemoteImageCacheVerification
{
    private static readonly Type Cache = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.RemoteImageCache", true)!;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;

    internal static void Run()
    {
        try
        {
            Cache.GetMethod("Clear", Static)!.Invoke(null, null);
            var uri = "base64://" + new string('A', 1024 * 1024);
            for (var index = 0; index < 4; index++) Store("large-" + index, uri);
            Check(!Contains("large-0") && Contains("large-1") && Contains("large-2") && Contains("large-3"),
                "The 8 MiB budget must evict the oldest Base64 URI.");
            Check(Bytes() is > 6 * 1024 * 1024 and <= 8 * 1024 * 1024, "Cache byte accounting exceeded its budget.");

            var before = Bytes();
            Store("oversized", "base64://" + new string('A', 4 * 1024 * 1024));
            Check(!Contains("oversized") && Bytes() == before && Contains("large-1"),
                "An oversized image must not displace existing cached images.");
            Store("large-1", "file:///replacement.png");
            Check(Bytes() == before - ((long)uri.Length - "file:///replacement.png".Length) * sizeof(char) && Contains("large-1"),
                "Replacing an entry retained its old byte charge.");

            Cache.GetMethod("Trim", Static)!.Invoke(null, [DateTimeOffset.UtcNow.AddMinutes(3)]);
            Check(Bytes() == 0 && !Contains("large-1") && !Contains("large-3"), "Expired image URIs were retained after trimming.");
            for (var index = 0; index < 257; index++) Store("small-" + index, "file:///small.png");
            Check(!Contains("small-0") && Contains("small-1") && Contains("small-256"), "The 256-entry cache limit was ignored.");

            var runtime = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!;
            runtime.GetMethod("BeginUnload")!.Invoke(null, null);
            Check(Bytes() == 0 && !Contains("small-256"), "Plugin unload retained cached image URIs.");
            Console.WriteLine("PASS RemoteImageCacheVerification: byte budget, oversized entries, replacement accounting, expiry, entry limit and unload.");
        }
        finally { Cache.GetMethod("Clear", Static)!.Invoke(null, null); }
    }

    private static void Store(string key, string uri) => Cache.GetMethod("Store", Static)!.Invoke(null, [key, uri, null, 123L]);
    private static bool Contains(string key) => (bool)Cache.GetMethod("TryGet", Static)!.Invoke(null, [key, null])!;
    private static long Bytes() => (long)Cache.GetField("_bytes", Static)!.GetValue(null)!;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
