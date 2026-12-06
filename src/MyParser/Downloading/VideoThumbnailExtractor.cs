using System.Diagnostics;
using SkiaSharp;

namespace Shirobot.Plugin.MyParser.Downloading;

/// <summary>
/// 优先用 SharpMP4 读取内嵌封面；需要解码视频首帧时使用可选的 FFmpeg。
/// QQ 协议端会按缩略图尺寸决定视频气泡比例，平台封面常被裁成 1:1 / 3:4，
/// 与视频真实比例不一致；使用首帧可以保证比例与视频一致。
/// </summary>
internal static class VideoThumbnailExtractor
{
    private const int MaxEdge = 720;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static Task<string> FitCoverToVideoAsync(string imagePath, int videoWidth, int videoHeight, CancellationToken cancellationToken)
    {
        if (videoWidth <= 0 || videoHeight <= 0) return Task.FromResult(imagePath);
        return Task.Run(() =>
        {
            using var input = File.OpenRead(imagePath);
            using var codec = SKCodec.Create(input);
            if (codec is null || (long)codec.Info.Width * codec.Info.Height > 32_000_000) return imagePath;
            var ratio = (double)videoWidth / videoHeight;
            if (Math.Abs((double)codec.Info.Width / codec.Info.Height / ratio - 1) < 0.01) return imagePath;

            // Keep all of the artwork when the only available cover has a different
            // shape. QQ uses these output dimensions to size the video bubble.
            var scale = (double)MaxEdge / Math.Max(videoWidth, videoHeight);
            var width = Math.Max(1, (int)Math.Round(videoWidth * scale));
            var height = Math.Max(1, (int)Math.Round(videoHeight * scale));
            var path = imagePath + $".video-{width}x{height}.jpg";
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            using var bitmap = SKBitmap.Decode(codec);
            if (bitmap is null) return imagePath;
            using var source = SKImage.FromBitmap(bitmap);
            using var surface = SKSurface.Create(new SKImageInfo(width, height));
            surface.Canvas.Clear(SKColors.Black);
            var fit = Math.Min((double)width / bitmap.Width, (double)height / bitmap.Height);
            var target = SKRect.Create((float)((width - bitmap.Width * fit) / 2),
                (float)((height - bitmap.Height * fit) / 2), (float)(bitmap.Width * fit), (float)(bitmap.Height * fit));
            surface.Canvas.DrawImage(source, target, new SKSamplingOptions(SKCubicResampler.CatmullRom));
            using var output = surface.Snapshot();
            using var data = output.Encode(SKEncodedImageFormat.Jpeg, 90);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = File.Create(temporary)) data.SaveTo(file);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
                return path;
            }
            finally { TryDelete(temporary); }
        }, cancellationToken);
    }

    public static async Task<string?> TryExtractEmbeddedCoverAsync(string videoPath, CancellationToken cancellationToken)
    {
        var path = videoPath + ".embedded-cover.jpg";
        if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            return await Task.Run(() =>
            {
                var cover = SharpMp4MediaService.ReadEmbeddedCover(videoPath);
                if (cover is null) return null;
                using var data = SKData.CreateCopy(cover);
                using var codec = SKCodec.Create(data);
                if (codec is null || (long)codec.Info.Width * codec.Info.Height > 32_000_000) return null;
                using var bitmap = SKBitmap.Decode(codec);
                if (bitmap is null) return null;
                using (var output = File.Create(temporary))
                    if (!bitmap.Encode(output, SKEncodedImageFormat.Jpeg, 88)) return null;
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
                DiagnosticLog.Info($"MyParser 使用 SharpMP4 内嵌封面作为缩略图: file={path}");
                return path;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            DiagnosticLog.Info($"MyParser 跳过 MP4 内嵌封面: error={ex.GetType().Name}");
            return null;
        }
        finally { TryDelete(temporary); }
    }

    public static async Task<string?> TryExtractFirstFrameAsync(
        PluginConfig config,
        string videoPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var thumbPath = videoPath + ".thumb.jpg";
            if (File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0)
            {
                return thumbPath;
            }

            var ffmpeg = ProviderDownloadService.ResolveFfmpegPath(config);
            if (ffmpeg is null)
            {
                DiagnosticLog.Info("MyParser 未配置 FFmpeg，跳过可选的视频首帧缩略图。");
                return null;
            }

            var tempPath = thumbPath + ".tmp.jpg";
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in new[]
                     {
                         "-hide_banner", "-loglevel", "error", "-y",
                         "-i", videoPath,
                         "-frames:v", "1",
                         // 等比缩放到长边不超过 MaxEdge，保持视频原始宽高比（含旋转元数据，ffmpeg 默认 autorotate）。
                         "-vf", $"scale='if(gte(iw,ih),min({MaxEdge},iw),-2)':'if(gte(iw,ih),-2,min({MaxEdge},ih))'",
                         "-q:v", "3",
                         tempPath,
                     })
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg 启动失败。");
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                TryDelete(tempPath);
                cancellationToken.ThrowIfCancellationRequested();
                BotLog.Warning($"MyParser 截取视频首帧超时（>{Timeout.TotalSeconds:F0}s），继续发送视频。");
                return null;
            }

            var stderr = await stderrTask.ConfigureAwait(false);
            await stdoutTask.ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
            {
                TryDelete(tempPath);
                var detail = stderr.Length > 500 ? stderr[^500..] : stderr;
                BotLog.Warning($"MyParser 截取视频首帧失败，继续发送视频: exit={process.ExitCode}, error={detail.Trim()}");
                return null;
            }

            File.Move(tempPath, thumbPath, overwrite: true);
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 已截取视频首帧作为缩略图: file={thumbPath}, bytes={new FileInfo(thumbPath).Length}");
            return thumbPath;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser 截取视频首帧异常，继续发送视频: error={ex.Message}");
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }
}
