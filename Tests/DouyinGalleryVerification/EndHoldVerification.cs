using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;
using ShiroBot.SDK.Plugin;

internal static class EndHoldVerification
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "myparser-end-hold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var runtime = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!;
        var factory = runtime.GetProperty("TemporaryDirectoryFactory")!;
        var previous = factory.GetValue(null);
        factory.SetValue(null, new Func<TemporaryDirectory>(() => new(directory, DateTimeOffset.UtcNow.AddHours(1))));
        var assembly = typeof(MyParserPlugin).Assembly;
        var sharp = assembly.GetType("Shirobot.Plugin.MyParser.Downloading.SharpMp4MediaService", true)!;
        var service = assembly.GetType("Shirobot.Plugin.MyParser.Downloading.ProviderDownloadService", true)!;
        try
        {
            foreach (var bframes in new[] { 0, 3 })
            {
                var source = Path.Combine(directory, $"source-{bframes}.mp4");
                var held = Path.Combine(directory, $"held-{bframes}.mp4");
                await Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=128x96:rate=10:duration=1",
                    "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:v", "libx264", "-bf", bframes.ToString(), "-pix_fmt", "yuv420p", "-c:a", "aac", source);
                sharp.GetMethod("HoldLastFrame")!.Invoke(null, [source, held, 0.8, CancellationToken.None]);
                var originalFrames = await Frames(source);
                var heldFrames = await Frames(held);
                Check(heldFrames.Length == originalFrames.Length, "Native hold must not duplicate compressed frames.");
                for (var i = 0; i < originalFrames.Length; i++)
                    Check(Math.Abs(Number(originalFrames[i], "pts_time") - Number(heldFrames[i], "pts_time")) < .001, "Display timestamps changed.");
                var tailDuration = Number(heldFrames.Last(), "duration_time");
                Check(tailDuration > .85, $"Final displayed frame must hold: {tailDuration}");
                Check(await Hashes(source, "v") == await Hashes(held, "v"), "Video data changed.");
                Check(await Hashes(source, "a") == await Hashes(held, "a"), "Audio data changed.");
                await Run("ffmpeg", "-v", "error", "-i", held, "-f", "null", "-");
                foreach (var loops in new[] { 1, 3 })
                {
                    var originalPath = Environment.GetEnvironmentVariable("PATH");
                    string output;
                    try
                    {
                        Environment.SetEnvironmentVariable("PATH", "");
                        output = await (Task<string>)service.GetMethod("MuxLoopingVideoWithAudioAsync")!.Invoke(Activator.CreateInstance(service),
                            [new PluginConfig(), source, null, CancellationToken.None, loops])!;
                    }
                    finally { Environment.SetEnvironmentVariable("PATH", originalPath); }
                    var baseline = Path.Combine(directory, $"baseline-{bframes}-{loops}.mp4");
                    sharp.GetMethod("MuxLoopingVideoWithAudio")!.Invoke(null, [source, null, baseline, CancellationToken.None, loops]);
                    // 像 iPhone 实况照片：每一遍放完都定格 1 秒，再放下一遍。
                    Check(Math.Abs(await Duration(output) - await Duration(baseline) - loops * Hold) < .05 * loops,
                        $"Every loop must end with a hold: output={await Duration(output)}, baseline={await Duration(baseline)}, loops={loops}.");
                    var holds = (await Frames(output)).Count(frame => Number(frame, "duration_time") > Hold);
                    Check(holds == loops, $"Expected one held frame per loop, got {holds} for {loops} loops.");
                    await Run("ffmpeg", "-v", "error", "-i", output, "-f", "null", "-");
                }
                Console.WriteLine($"PASS: B-frames={bframes}, frame held after every loop, PTS and media data preserved, native playback with 1/3 loops.");
            }
            // An MP4 beginning between keyframes forces the external fallback.
            var transport = Path.Combine(directory, "fallback.mp4");
            await Run("ffmpeg", "-v", "error", "-i", Path.Combine(directory, "source-0.mp4"), "-ss", "0.1", "-c", "copy", "-copyinkf", transport);
            var fallback = await (Task<string>)service.GetMethod("MuxLoopingVideoWithAudioAsync")!.Invoke(Activator.CreateInstance(service),
                [new PluginConfig { FfmpegPath = "ffmpeg" }, transport, null, CancellationToken.None, 1])!;
            Check(Math.Abs(await Duration(fallback) - (await Duration(transport) + Hold)) < .15, "FFmpeg fallback missed the hold.");
            var looped = await (Task<string>)service.GetMethod("MuxLoopingVideoWithAudioAsync")!.Invoke(Activator.CreateInstance(service),
                [new PluginConfig { FfmpegPath = "ffmpeg" }, transport, null, CancellationToken.None, 3])!;
            Check(Math.Abs(await Duration(looped) - 3 * (await Duration(transport) + Hold)) < .3, "FFmpeg fallback must hold after every loop.");
            await Run("ffmpeg", "-v", "error", "-i", fallback, "-f", "null", "-");
            Console.WriteLine("PASS: FFmpeg fallback holds the final frame after every loop.");
            await VerifyKeyPhotoCyclesAsync(directory, service);
        }
        finally { factory.SetValue(null, previous); Directory.Delete(directory, true); }
    }
    /// <summary>与 ProviderDownloadService.LivePhotoHoldSeconds 一致。</summary>
    private const double Hold = 1.0;

    private static async Task VerifyKeyPhotoCyclesAsync(string directory, Type service)
    {
        var motion = Path.Combine(directory, "key-photo-motion.mp4");
        var keyPhoto = Path.Combine(directory, "key-photo.png");
        await Run("ffmpeg", "-v", "error",
            "-f", "lavfi", "-i", "color=red:size=128x96:rate=25:duration=0.6",
            "-f", "lavfi", "-i", "color=blue:size=128x96:rate=25:duration=0.4",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]",
            "-map", "[v]", "-map", "2:a:0", "-c:v", "libx264", "-c:a", "aac", motion);
        await Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=lime:size=72x96", "-frames:v", "1", keyPhoto);
        var request = new ProviderLivePhotoVideoRequest(motion, keyPhoto, LoopCount: 3);
        var native = await (Task<string>)service.GetMethod("BuildLivePhotoVideoAsync")!.Invoke(Activator.CreateInstance(service),
            [new PluginConfig(), request, CancellationToken.None])!;
        Check(Math.Abs(await Duration(native) - 6) < 0.08, "The default path must hold the motion video's last frame.");
        var result = await (Task<string>)service.GetMethod("BuildLivePhotoVideoAsync")!.Invoke(Activator.CreateInstance(service),
            [new PluginConfig { UseFfmpegLivePhotoKeyFrame = true }, request, CancellationToken.None])!;
        var pixels = Path.Combine(directory, "key-photo-cycle.rgb");
        await Run("ffmpeg", "-v", "error", "-i", result, "-vf", "scale=1:1,format=rgb24", "-f", "rawvideo", pixels);
        var rgb = await File.ReadAllBytesAsync(pixels);
        const int framesPerCycle = 228; // 1 s motion, two 0.4 s fades, and 2 s on the selected photo.
        Check(rgb.Length == framesPerCycle * request.LoopCount * 3, $"Unexpected Live Photo frame count: {rgb.Length / 3}.");
        for (var cycle = 0; cycle < request.LoopCount; cycle++)
        {
            (byte R, byte G, byte B) Pixel(int frame)
            {
                var offset = (cycle * framesPerCycle + frame) * 3;
                return (rgb[offset], rgb[offset + 1], rgb[offset + 2]);
            }

            var first = Pixel(0);
            var lastMotion = Pixel(55);
            var fadeToKey = Pixel(72);
            var keyStart = Pixel(85);
            var keyEnd = Pixel(203);
            var fadeToMotion = Pixel(216);
            var last = Pixel(227);
            Check(first is { R: > 220, G: < 35, B: < 35 }, "Cycle did not start with motion.");
            Check(lastMotion is { B: > 220, R: < 35, G: < 35 }, "Motion ended before its final frame.");
            Check(fadeToKey is { G: > 80 and < 180, B: > 80 and < 180 }, "Motion did not fade to the selected photo.");
            Check(keyStart is { G: > 220, R: < 35, B: < 35 } && keyEnd == keyStart, "The selected photo did not hold for two seconds.");
            Check(fadeToMotion is { R: > 80 and < 180, G: > 80 and < 180 }, "The selected photo did not fade back to motion.");
            Check(last is { R: > 220, G: < 35, B: < 35 }, "Cycle did not finish near its next first frame.");
        }
        Console.WriteLine("PASS: three Live Photo cycles preserve motion, fade both ways, and hold the selected key photo for two seconds.");
    }

    private static async Task<JsonElement[]> Frames(string path)
    {
        using var doc = JsonDocument.Parse(await Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_frames", "-of", "json", path));
        return doc.RootElement.GetProperty("frames").EnumerateArray().Select(e => e.Clone()).ToArray();
    }
    private static async Task<string> Hashes(string path, string stream)
    {
        using var doc = JsonDocument.Parse(await Run("ffprobe", "-v", "error", "-select_streams", stream + ":0", "-show_packets", "-show_data_hash", "sha256", "-of", "json", path));
        return string.Join("|", doc.RootElement.GetProperty("packets").EnumerateArray().Select(e => e.GetProperty("data_hash").GetString()));
    }
    private static async Task<double> Duration(string path)
    {
        using var doc = JsonDocument.Parse(await Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_streams", "-of", "json", path));
        return Number(doc.RootElement.GetProperty("streams")[0], "duration");
    }
    private static double Number(JsonElement value, string property) => double.Parse(value.GetProperty(property).GetString()!, CultureInfo.InvariantCulture);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task<string> Run(string tool, params string[] args)
    {
        var info = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in args) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new Exception(await stderr);
        return await stdout;
    }
}
