using System.Diagnostics;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.Downloading;

internal static class LivePhotoVideoRenderer
{
    private const int FramesPerSecond = 60;
    private const double TransitionSeconds = 0.4;
    private const double KeyPhotoHoldSeconds = 2.0;

    public static async Task RenderCycleAsync(
        string ffmpeg, ProviderLivePhotoVideoRequest request, double motionDuration, string outputPath,
        CancellationToken cancellationToken)
    {
        var motionFrames = Math.Max(1, (int)Math.Round(motionDuration * FramesPerSecond));
        var motionEnd = (double)motionFrames / FramesPerSecond;
        var returnStart = motionEnd + TransitionSeconds + KeyPhotoHoldSeconds;
        var cycleEnd = returnStart + TransitionSeconds;
        var cycleFrames = motionFrames + (int)Math.Round((cycleEnd - motionEnd) * FramesPerSecond);

        // Match the video canvas and center-crop the key photo to preserve its proportions.
        var graph =
            $"[0:v:0]setpts=PTS-STARTPTS,fps={FramesPerSecond}:start_time=0,scale=trunc(iw/2)*2:trunc(ih/2)*2,setsar=1,format=yuv420p[motion];"
            + $"[1:v:0]fps={FramesPerSecond},format=yuv420p[photo];"
            + "[photo][motion]scale2ref=w=iw:h=ih:force_original_aspect_ratio=increase:force_divisible_by=2[scaled][video];"
            + "[video]split=3[clip][head][canvas];"
            + "[canvas]trim=end_frame=1[base];"
            + "[base][scaled]overlay=x=(W-w)/2:y=(H-h)/2:shortest=1,setsar=1[cover];"
            + FormattableString.Invariant($"[cover]tpad=stop_mode=clone:stop_duration={KeyPhotoHoldSeconds + 2 * TransitionSeconds},setpts=N[held];")
            + FormattableString.Invariant($"[head]trim=end_frame=1,tpad=stop_mode=clone:stop_duration={TransitionSeconds},setpts=N[first];")
            + FormattableString.Invariant($"[clip]trim=end_frame={motionFrames},tpad=stop_mode=clone:stop_duration={TransitionSeconds},setpts=N[tail];")
            + FormattableString.Invariant($"[tail][held]xfade=duration={TransitionSeconds}:offset={motionEnd}[display];")
            + FormattableString.Invariant($"[display][first]xfade=duration={TransitionSeconds}:offset={returnStart},trim=end_frame={cycleFrames}[out]");

        var info = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            "-i", request.MotionVideoPath, "-i", request.KeyPhotoPath!,
            "-filter_complex_threads", "1", "-filter_complex", graph,
            "-map", "[out]", "-map", "0:a:0?",
            "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-af", FormattableString.Invariant($"atrim=duration={motionEnd},apad"),
            "-shortest", outputPath,
        })
            info.ArgumentList.Add(argument);

        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg 启动失败。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var error = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException("ffmpeg 合成 Live Photo 失败：" + error[^Math.Min(error.Length, 2000)..]);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Live Photo 合成超过 5 分钟。");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            await errors.ConfigureAwait(false);
        }
    }
}
