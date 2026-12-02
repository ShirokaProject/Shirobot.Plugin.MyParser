using System.Diagnostics;
using System.Globalization;
using System.Text;
using SilkCodec.NET;
using Shirobot.Plugin.MyParser.Parsing;
using ShiroBot.SDK.Abstractions;

namespace Shirobot.Plugin.MyParser.Downloading;

internal sealed class ProviderDownloadService
{
    /// <summary>Live Photo 每放完一遍定格的时长（像 iPhone 实况照片：动一下，停住，再动）。</summary>
    private const double LivePhotoHoldSeconds = 1.0;
    public Task<(string FileUri, string LocalPath)> DownloadProviderVideoAsync(
        PluginConfig config,
        ProviderVideoDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        return MyParserRuntime.GetOrAddVideoDownloadAsync(request.CacheKey, async () =>
        {
            var candidates = request.CandidateUrls.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct().ToArray();
            if (candidates.Length == 0)
            {
                throw new InvalidOperationException($"{request.PlatformDisplayName} 没有可下载的视频地址。");
            }

            Exception? lastError = null;
            foreach (var url in candidates)
            {
                try
                {
                    return await DownloadProviderVideoCandidateAsync(config, request, url, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException)
                {
                    lastError = ex;
                }
            }

            throw new InvalidOperationException($"{request.PlatformDisplayName} 视频下载失败：{lastError?.Message ?? "无可用地址"}", lastError);
        });
    }

    public Task<ProviderLiveReplayClipDownloadResult> DownloadLiveReplayClipAsync(
        PluginConfig config,
        ProviderLiveReplayClipDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        var downloader = new LiveReplayClipDownloader(config, this);
        return downloader.DownloadAsync(request, cancellationToken);
    }

    public Task<(string FileUri, string LocalPath)> DownloadProviderAudioAsync(
        PluginConfig config,
        ProviderAudioDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        return MyParserRuntime.GetOrAddVideoDownloadAsync(request.CacheKey, () => DownloadProviderAudioCoreAsync(config, request, cancellationToken));
    }

    public async Task<string> BuildLivePhotoVideoAsync(
        PluginConfig config,
        ProviderLivePhotoVideoRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(request.LoopCount, 1);
        cancellationToken.ThrowIfCancellationRequested();
        // Frame compositing is optional; do not launch an auto-discovered ffmpeg for the normal Live Photo path.
        var ffmpeg = config.UseFfmpegLivePhotoKeyFrame ? ResolveFfmpegPath(config) : null;
        if (!string.IsNullOrWhiteSpace(request.KeyPhotoPath) && ffmpeg is not null)
        {
            var directory = MyParserRuntime.CreateTempDirectory();
            try
            {
                Directory.CreateDirectory(directory);
                var cyclePath = Path.Combine(directory, "live-photo-cycle.mp4");
                var outputPath = Path.Combine(directory, "live-photo.mp4");
                var motionDuration = await ProbeMediaDurationAsync(ffmpeg, request.MotionVideoPath, cancellationToken, video: true);
                await LivePhotoVideoRenderer.RenderCycleAsync(ffmpeg, request, motionDuration, cyclePath, cancellationToken);
                await Task.Run(() => SharpMp4MediaService.MuxLoopingVideoWithAudio(
                    cyclePath, request.BackgroundAudioPath, outputPath, cancellationToken, request.LoopCount), cancellationToken);
                await ValidateMuxedVideoAsync(outputPath, cancellationToken);
                if (new FileInfo(outputPath).Length > GetMaxBytes(config))
                    throw new InvalidOperationException($"Live Photo 合成文件超过 {config.MaxVideoDownloadMegabytes}MB 限制。");
                DeleteLivePhotoCycle(cyclePath);
                return outputPath;
            }
            catch (OperationCanceledException)
            {
                CleanupEncodingDirectory(directory);
                throw;
            }
            catch (Exception error)
            {
                CleanupEncodingDirectory(directory);
                DiagnosticLog.Warning($"MyParser Live Photo 展示帧合成失败，回退末帧定格: error={error.Message}");
            }
        }

        return await MuxLoopingVideoWithAudioAsync(config, request.MotionVideoPath, request.BackgroundAudioPath,
            cancellationToken, request.LoopCount);
    }

    private static void DeleteLivePhotoCycle(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Warning($"MyParser Live Photo 临时片段清理失败: error={error.Message}");
        }
    }

    public async Task<string> MuxLoopingVideoWithAudioAsync(
        PluginConfig config,
        string videoPath,
        string? audioPath,
        CancellationToken cancellationToken = default,
        int loopCount = 3)
    {
        return await CreateGalleryVideoWithAudioAsync(config, videoPath, audioPath, false, cancellationToken, loopCount);
    }

    public Task<string> CreateStillImageVideoWithAudioAsync(
        PluginConfig config,
        string imagePath,
        string audioPath,
        CancellationToken cancellationToken = default)
        => CreateGalleryVideoWithAudioAsync(config, imagePath, audioPath, true, cancellationToken);

    private static async Task<string> CreateGalleryVideoWithAudioAsync(
        PluginConfig config,
        string visualPath,
        string? audioPath,
        bool stillImage,
        CancellationToken cancellationToken,
        int loopCount = 3)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(loopCount, 1);
        var directory = MyParserRuntime.CreateTempDirectory();
        var outputPath = Path.Combine(directory, stillImage ? "original-sound.mp4" : "live-photo.mp4");
        try
        {
            try
            {
                await Task.Run(() =>
                {
                    if (stillImage)
                    {
                        SharpMp4StillVideo.Encode(visualPath, audioPath!, outputPath, cancellationToken);
                        return;
                    }
                    // 定格末帧后再循环，避免解码和重编码原视频。
                    var heldClipPath = outputPath + ".clip.mp4";
                    try
                    {
                        SharpMp4MediaService.HoldLastFrame(visualPath, heldClipPath, LivePhotoHoldSeconds, cancellationToken);
                        SharpMp4MediaService.MuxLoopingVideoWithAudio(heldClipPath, audioPath, outputPath, cancellationToken, loopCount);
                    }
                    finally { DeleteLivePhotoCycle(heldClipPath); }
                }, cancellationToken).ConfigureAwait(false);
                SharpMp4MediaService.Validate(outputPath);
                if (new FileInfo(outputPath).Length > GetMaxBytes(config))
                    throw new InvalidDataException("合成视频超过文件大小限制。");
                return outputPath;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ffmpeg = ResolveFfmpegPath(config)
                    ?? throw new InvalidDataException("内置视频合成无法处理此媒体，且未找到 FFmpeg 回退。", error);
                DiagnosticLog.Warning($"MyParser SharpMP4 视频合成失败，回退 ffmpeg: error={error.GetType().Name}");
                return await CreateVideoWithFfmpegAsync(ffmpeg, config, visualPath, audioPath, outputPath, stillImage,
                    cancellationToken, loopCount).ConfigureAwait(false);
            }
        }
        catch
        {
            CleanupEncodingDirectory(directory);
            throw;
        }
    }

    private static async Task<string> CreateVideoWithFfmpegAsync(
        string ffmpeg, PluginConfig config, string visualPath, string? audioPath, string outputPath, bool stillImage,
        CancellationToken cancellationToken, int loopCount)
    {
        var keepEmbeddedAudio = false;
        if (!stillImage)
        {
            try { keepEmbeddedAudio = SharpMp4MediaService.HasEmbeddedAudio(visualPath); }
            catch (Exception ex)
            {
                DiagnosticLog.Warning($"MyParser Live Photo 原声音轨检查失败: error={ex.GetType().Name}");
            }
        }
        var mixAudio = keepEmbeddedAudio && audioPath is not null;
        var duration = await ProbeMediaDurationAsync(ffmpeg, stillImage ? audioPath! : visualPath, cancellationToken, video: !stillImage);
        var originalDuration = duration;
        // 每一遍 = 原视频 + 定格；循环 loopCount 遍，配乐更长时一直循环到配乐结束。
        if (!stillImage) duration = (duration + LivePhotoHoldSeconds) * loopCount;
        if (mixAudio) duration = Math.Max(duration, await ProbeMediaDurationAsync(ffmpeg, audioPath!, cancellationToken));
        var motionDuration = duration;
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" })
            psi.ArgumentList.Add(argument);
        if (stillImage)
        {
            psi.ArgumentList.Add("-loop");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-framerate");
            psi.ArgumentList.Add("20");
        }

        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(visualPath);
        if (mixAudio)
        {
            foreach (var argument in new[] { "-i", audioPath!, "-filter_complex",
                $"[0:a:0]atrim=duration={originalDuration.ToString(CultureInfo.InvariantCulture)},apad[original];[1:a:0]apad[music];[original][music]amix=inputs=2:duration=longest:dropout_transition=0:normalize=1[mixed]",
                "-map", "0:v:0", "-map", "[mixed]" })
                psi.ArgumentList.Add(argument);
        }
        else if (keepEmbeddedAudio)
        {
            foreach (var argument in new[] { "-map", "0:v:0", "-map", "0:a:0", "-af", $"atrim=duration={motionDuration.ToString(CultureInfo.InvariantCulture)},apad" })
                psi.ArgumentList.Add(argument);
        }
        else if (audioPath is not null)
        {
            foreach (var argument in new[] { "-i", audioPath, "-map", "0:v:0", "-map", "1:a:0", "-af", $"atrim=duration={motionDuration.ToString(CultureInfo.InvariantCulture)},apad" })
                psi.ArgumentList.Add(argument);
        }
        else
        {
            foreach (var argument in new[] { "-map", "0:v:0", "-an" }) psi.ArgumentList.Add(argument);
        }
        if (stillImage)
        {
            foreach (var argument in new[]
                     {
                         "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p",
                     })
                psi.ArgumentList.Add(argument);
        }
        else
        {
            foreach (var argument in new[]
                     {
                         // 末尾定格后整段循环（Live Photo 只有几秒，loop 滤镜缓存的帧数很少）；时长由 -t 截断。
                         "-vf", $"tpad=stop_mode=clone:stop_duration={LivePhotoHoldSeconds.ToString(CultureInfo.InvariantCulture)},loop=loop=-1:size=32767:start=0,scale=trunc(iw/2)*2:trunc(ih/2)*2",
                         "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p",
                     })
                psi.ArgumentList.Add(argument);
        }

        foreach (var argument in new[] { "-c:a", "aac", "-b:a", "128k", "-t", duration.ToString("0.###", CultureInfo.InvariantCulture), "-movflags", "+faststart", outputPath })
            psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg 启动失败。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("图文音乐合成超过 5 分钟。");
            }

            var stderr = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException("ffmpeg 合成图文音乐失败：" + stderr[^Math.Min(stderr.Length, 2000)..]);
            }

            await ValidateMuxedVideoAsync(outputPath, cancellationToken).ConfigureAwait(false);
            if (config.MaxVideoDownloadMegabytes > 0
                && new FileInfo(outputPath).Length > config.MaxVideoDownloadMegabytes * 1024L * 1024L)
            {
                throw new InvalidOperationException($"图文音乐合成文件超过 {config.MaxVideoDownloadMegabytes}MB 限制。");
            }

            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 图文合成音乐完成: visual={visualPath}, still_image={stillImage}, audio={audioPath}, output={outputPath}");
            return outputPath;
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException) { }
            }
        }
    }

    private static async Task<double> ProbeMediaDurationAsync(string ffmpeg, string mediaPath, CancellationToken cancellationToken, bool video = false)
    {
        var probeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", probeName);
        if (!File.Exists(ffprobe)) ffprobe = FindOnPath(probeName) ?? "";
        if (string.IsNullOrWhiteSpace(ffprobe))
            throw new InvalidOperationException("图文音乐合成需要 ffprobe；请将 ffprobe 与 ffmpeg 放在同一目录或加入 PATH。");

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (video)
        {
            psi.ArgumentList.Add("-select_streams");
            psi.ArgumentList.Add("v:0");
        }
        foreach (var argument in new[] { "-v", "error", "-show_entries", video ? "stream=duration" : "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", mediaPath })
            psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffprobe 启动失败。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("探测图文媒体时长超时。");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0
            || !double.TryParse(stdout.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
            || !double.IsFinite(duration) || duration <= 0)
            throw new InvalidDataException("无法获取图文媒体时长：" + stderr[^Math.Min(stderr.Length, 500)..]);
        return duration;
    }

    public async Task<IReadOnlyList<ProviderRecordVariant>> BuildSilkRecordVariantsAsync(
        PluginConfig config,
        ProviderRecordBuildRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = MyParserRuntime.CreateTempDirectory();
        Directory.CreateDirectory(directory);
        var safeBaseName = SanitizeFileName($"{request.FileNamePrefix}_{request.MediaId}", 120);

        var pc = new ProviderRecordVariant(
            "pc-best",
            "电脑最优",
            "pcm_rate=24000 silk_rate=35000 max=24000 tencent=true profile=Flat encoder=SilkCodec.NET/1.2.2",
            Path.Combine(directory, safeBaseName + "_pc_24k_35000_silkcodecnet_122.silk"),
            35000);

        var variants = new[] { pc };

        try
        {
            foreach (var variant in variants)
            {
                if (File.Exists(variant.Path) && new FileInfo(variant.Path).Length > 0)
                    continue;
                await EncodeSilkAsync(config, request, variant.Path, variant.SilkRate, cancellationToken).ConfigureAwait(false);
            }
            return variants;
        }
        catch
        {
            CleanupEncodingDirectory(directory);
            throw;
        }
    }

    public static async Task<string> BuildRecordUriAsync(string localPath, CancellationToken cancellationToken = default)
    {
        var bytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
        return "base64://" + Convert.ToBase64String(bytes);
    }

    public async Task<(string FileUri, string LocalPath)> DownloadMuxedProviderVideoAsync(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        var (video, audio, estimatedBytes) = await SelectMuxedDownloadStreamsAsync(config, request, cancellationToken);
        if (estimatedBytes is not null)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser {request.PlatformDisplayName} 下载前大小预估: {request.IdentifierName}={request.MediaId}, video={FormatSize(video.EstimatedBytes)}, audio={FormatSize(audio.EstimatedBytes)}, total={FormatSize(estimatedBytes.Value)}, limit={config.MaxVideoDownloadMegabytes}MB");
        }

        var cacheKey = $"{request.CacheKeyPrefix}:v{video.Stream.QualityId}:{video.Stream.CodecName}:a{audio.Stream.StreamId}";
        return await MyParserRuntime.GetOrAddVideoDownloadAsync(cacheKey, () => DownloadMuxedProviderVideoCoreAsync(config, request, video.Stream with { Url = video.Url, BackupUrls = [] }, audio.Stream with { Url = audio.Url, BackupUrls = [] }, cancellationToken));
    }

    public Task<long> DownloadAsync(
        HttpRangeDownloadRequest request,
        bool logProgress,
        int intervalSeconds,
        string logPrefix,
        string identifierName,
        CancellationToken cancellationToken = default)
    {
        var downloader = new Downloader(new DownloadProgressLogger(logProgress, intervalSeconds, logPrefix, identifierName));
        return downloader.DownloadAsync(request, cancellationToken);
    }

    public Task<(long? ContentLength, bool AcceptRanges)> ProbeDownloadAsync(
        HttpRangeDownloadRequest request,
        bool logProgress,
        int intervalSeconds,
        string logPrefix,
        string identifierName,
        CancellationToken cancellationToken = default)
    {
        var downloader = new Downloader(new DownloadProgressLogger(logProgress, intervalSeconds, logPrefix, identifierName));
        return downloader.ProbeAsync(request, cancellationToken);
    }

    private async Task<(MuxedStreamProbe Video, MuxedStreamProbe Audio, long? EstimatedBytes)> SelectMuxedDownloadStreamsAsync(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        CancellationToken cancellationToken)
    {
        var videos = request.VideoStreams.Count > 0 ? request.VideoStreams : throw new InvalidOperationException($"{request.PlatformDisplayName} 没有可下载的视频流。");
        var audios = request.AudioStreams.Count > 0 ? request.AudioStreams : throw new InvalidOperationException($"{request.PlatformDisplayName} 没有可下载的音频流。");
        var maxBytes = GetMaxBytes(config);
        MuxedStreamProbe? firstVideoProbe = null;
        Exception? lastVideoError = null;
        var audioProbe = await SelectMuxedAudioProbeAsync(config, request, audios, maxBytes, cancellationToken);
        foreach (var video in videos)
        {
            MuxedStreamProbe videoProbe;
            try
            {
                videoProbe = await ProbeMuxedStreamAsync(config, request, video, "视频流", maxBytes, cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                lastVideoError = ex;
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser {request.PlatformDisplayName} 视频流不可用，尝试下一条: stream={video.StreamId}, error={ex.Message}");
                continue;
            }
            firstVideoProbe ??= videoProbe;
            var estimated = EstimateTotalBytes(videoProbe.EstimatedBytes, audioProbe.EstimatedBytes);
            if (IsWithinLimit(videoProbe.EstimatedBytes, maxBytes)
                && IsWithinLimit(audioProbe.EstimatedBytes, maxBytes)
                && IsWithinLimit(estimated, maxBytes))
            {
                if (!ReferenceEquals(videoProbe.Stream, videos[0]) || !ReferenceEquals(audioProbe.Stream, audios[0]))
                {
                    global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser {request.PlatformDisplayName} 因文件大小自动降级: {request.IdentifierName}={request.MediaId}, quality={videoProbe.Stream.QualityName}, fps={videoProbe.Stream.Fps}, size={videoProbe.Stream.Width}x{videoProbe.Stream.Height}, codec={videoProbe.Stream.CodecName}, estimated_total={FormatSize(estimated)}");
                }

                return (videoProbe, audioProbe, estimated);
            }

            if (!config.AutoFallbackQualityBySize)
            {
                ThrowMuxedTooLarge(request, videoProbe, audioProbe, estimated, maxBytes);
            }
        }

        var fallbackVideo = firstVideoProbe ?? throw new InvalidOperationException($"{request.PlatformDisplayName} 没有可下载的视频流：{lastVideoError?.Message ?? "所有地址均不可用"}", lastVideoError);
        ThrowMuxedTooLarge(request, fallbackVideo, audioProbe, EstimateTotalBytes(fallbackVideo.EstimatedBytes, audioProbe.EstimatedBytes), maxBytes);
        throw new UnreachableException();
    }

    private async Task<MuxedStreamProbe> SelectMuxedAudioProbeAsync(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        IReadOnlyList<ProviderMuxedMediaStream> audios,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        MuxedStreamProbe? firstProbe = null;
        Exception? lastAudioError = null;
        foreach (var audio in audios)
        {
            MuxedStreamProbe probe;
            try
            {
                probe = await ProbeMuxedStreamAsync(config, request, audio, "音频流", maxBytes, cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                lastAudioError = ex;
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser {request.PlatformDisplayName} 音频流不可用，尝试下一条: stream={audio.StreamId}, error={ex.Message}");
                continue;
            }
            firstProbe ??= probe;
            if (IsWithinLimit(probe.EstimatedBytes, maxBytes))
            {
                return probe;
            }

            if (!config.AutoFallbackQualityBySize)
            {
                ThrowMuxedTooLarge(request, probe, probe, probe.EstimatedBytes, maxBytes);
            }
        }

        return firstProbe ?? throw new InvalidOperationException($"{request.PlatformDisplayName} 没有可下载的音频流：{lastAudioError?.Message ?? "所有地址均不可用"}", lastAudioError);
    }

    private async Task<MuxedStreamProbe> ProbeMuxedStreamAsync(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        ProviderMuxedMediaStream stream,
        string label,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        foreach (var url in stream.UrlCandidates.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct())
        {
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 300)));
                var downloadRequest = CreateMuxedRangeRequest(config, request, stream, url, string.Empty, label, maxBytes);
                var probe = await ProbeDownloadAsync(downloadRequest, config.LogDownloadProgress, 2, "MyParser", request.IdentifierName, probeCts.Token);
                return new MuxedStreamProbe(stream, url, probe.ContentLength);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException($"{request.PlatformDisplayName} {label}大小探测失败：{lastError?.Message ?? "无可用地址"}", lastError);
    }

    private async Task<(string FileUri, string LocalPath)> DownloadMuxedProviderVideoCoreAsync(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        ProviderMuxedMediaStream video,
        ProviderMuxedMediaStream audio,
        CancellationToken cancellationToken)
    {
        var dir = MyParserRuntime.CreateTempDirectory();
        Directory.CreateDirectory(dir);
        var title = SanitizeFileName(string.IsNullOrWhiteSpace(request.Title) ? request.MediaId : request.Title!, 80);
        var unique = $"{SanitizeFileName(request.MediaId, 32)}_{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        var videoPath = Path.Combine(dir, $"{unique}_video.m4s");
        var audioPath = Path.Combine(dir, $"{unique}_audio.m4s");
        var outputPath = GetAvailableOutputPath(dir, $"{title}.mp4");

        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser {request.PlatformDisplayName} 音视频流并发下载开始: {request.IdentifierName}={request.MediaId}, video={Path.GetFileName(videoPath)}, audio={Path.GetFileName(audioPath)}, output={Path.GetFileName(outputPath)}");
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var videoTask = DownloadMuxedStreamAsync(config, request, video, videoPath, "视频流", linkedCts.Token);
        var audioTask = DownloadMuxedStreamAsync(config, request, audio, audioPath, "音频流", linkedCts.Token);
        try
        {
            await Task.WhenAll(videoTask, audioTask);
        }
        catch
        {
            await linkedCts.CancelAsync();
            try
            {
                await Task.WhenAll(videoTask, audioTask);
            }
            catch
            {
                // Preserve the original download failure below.
            }

            throw;
        }

        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser {request.PlatformDisplayName} 音视频流并发下载完成，开始 SharpMP4 合并: {request.IdentifierName}={request.MediaId}");
        await MuxAsync(config, videoPath, audioPath, outputPath, cancellationToken);
        await ValidateMuxedVideoAsync(outputPath, cancellationToken);

        return (new Uri(outputPath).AbsoluteUri, outputPath);
    }

    private async Task DownloadMuxedStreamAsync(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        ProviderMuxedMediaStream stream,
        string path,
        string label,
        CancellationToken cancellationToken)
    {
        var urls = stream.UrlCandidates.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct().ToArray();
        if (urls.Length == 0)
        {
            throw new InvalidOperationException($"{request.PlatformDisplayName} {label}没有可用下载地址。");
        }

        var maxBytes = GetMaxBytes(config);
        Exception? lastError = null;
        foreach (var url in urls)
        {
            try
            {
                var downloadRequest = CreateMuxedRangeRequest(config, request, stream, url, path, label, maxBytes);
                var total = await DownloadAsync(downloadRequest, config.LogDownloadProgress, 2, "MyParser", request.IdentifierName, cancellationToken);
                if (total <= 0)
                {
                    throw new InvalidOperationException($"{request.PlatformDisplayName} {label}下载到空文件。");
                }

                return;
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException($"{request.PlatformDisplayName} {label}下载失败：{ex.Message}", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                if (IsNonRetriableDownloadError(ex))
                {
                    throw;
                }

                lastError = ex;
            }
        }

        throw new InvalidOperationException($"{request.PlatformDisplayName} {label}下载失败：{lastError?.Message ?? "无可用地址"}", lastError);
    }

    private HttpRangeDownloadRequest CreateMuxedRangeRequest(
        PluginConfig config,
        ProviderMuxedVideoDownloadRequest request,
        ProviderMuxedMediaStream stream,
        string url,
        string path,
        string label,
        long maxBytes)
    {
        return new HttpRangeDownloadRequest(
            url,
            path,
            request.MediaId,
            maxBytes,
            true,
            1,
            Math.Clamp(config.ParallelDownloadThreads, 0, 64),
            (method, range) => request.CreateRequest(method, url, range),
            statusCode => new InvalidOperationException($"{request.PlatformDisplayName} {label}下载 HTTP {(int)statusCode}"),
            bytes => new InvalidOperationException($"{request.PlatformDisplayName} {label}文件过大：{bytes / 1024 / 1024}MB > {config.MaxVideoDownloadMegabytes}MB"),
            () => new InvalidOperationException($"{request.PlatformDisplayName} {label}文件超过限制：{config.MaxVideoDownloadMegabytes}MB"),
            (index, statusCode) => new InvalidOperationException($"{request.PlatformDisplayName} {label}分片 {index} 不支持 Range：HTTP {(int)statusCode}"),
            (index, contentRange) => new InvalidOperationException($"{request.PlatformDisplayName} {label}分片 {index} Content-Range 不匹配：{contentRange}"),
            (index, copied, expected) => new InvalidOperationException($"{request.PlatformDisplayName} {label}分片 {index} 大小不匹配：{copied} != {expected}"),
            (total, expected) => new InvalidOperationException($"{request.PlatformDisplayName} {label}分片合并大小不一致：{total} != {expected}"),
            ex => global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser {request.PlatformDisplayName} {label}并发下载失败，回退普通下载: {request.IdentifierName}={request.MediaId}, quality={stream.QualityName}, error={ex.Message}"),
            config.HttpProxy,
            request.PlatformId.Equals("youtube", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(string FileUri, string LocalPath)> DownloadProviderAudioCoreAsync(
        PluginConfig config,
        ProviderAudioDownloadRequest request,
        CancellationToken cancellationToken)
    {
        var dir = MyParserRuntime.CreateTempDirectory();
        Directory.CreateDirectory(dir);
        var extension = string.IsNullOrWhiteSpace(request.FileExtension) ? "mp3" : request.FileExtension.Trim('.');
        var path = Path.Combine(dir, $"{SanitizeFileName(request.FileNamePrefix, 160)}.{extension}");
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            return (new Uri(path).AbsoluteUri, path);
        }

        var maxBytes = GetMaxBytes(config);
        var downloadRequest = new HttpRangeDownloadRequest(
            request.Url,
            path,
            request.MediaId,
            maxBytes,
            false,
            long.MaxValue,
            1,
            (method, range) => request.CreateRequest(method, request.Url, range),
            statusCode => new InvalidOperationException($"{request.PlatformDisplayName} 音频下载 HTTP {(int)statusCode}"),
            bytes => new InvalidOperationException($"{request.PlatformDisplayName} 音频文件过大：{bytes / 1024 / 1024}MB > {config.MaxVideoDownloadMegabytes}MB"),
            () => new InvalidOperationException($"{request.PlatformDisplayName} 音频文件超过限制：{config.MaxVideoDownloadMegabytes}MB"),
            (index, statusCode) => new InvalidOperationException($"{request.PlatformDisplayName} 音频分片 {index} 不支持 Range：HTTP {(int)statusCode}"),
            (index, contentRange) => new InvalidOperationException($"{request.PlatformDisplayName} 音频分片 {index} Content-Range 不匹配：{contentRange}"),
            (index, copied, expected) => new InvalidOperationException($"{request.PlatformDisplayName} 音频分片 {index} 大小不匹配：{copied} != {expected}"),
            (total, expected) => new InvalidOperationException($"{request.PlatformDisplayName} 音频分片合并大小不一致：{total} != {expected}"),
            HttpProxy: config.HttpProxy);

        var total = await DownloadAsync(downloadRequest, config.LogDownloadProgress, 2, $"MyParser {request.PlatformDisplayName}", request.IdentifierName, cancellationToken).ConfigureAwait(false);
        if (total <= 0)
        {
            throw new InvalidDataException($"{request.PlatformDisplayName} 音频下载到空文件。");
        }

        // Douyin can return an MP4 AAC container from a URL named .mp3.
        // Preserve its actual container extension for fallback file uploads.
        bool isMp4Audio;
        using (var input = File.OpenRead(path))
        {
            var header = new byte[12];
            isMp4Audio = input.Read(header) == header.Length && header.AsSpan(4, 4).SequenceEqual("ftyp"u8);
        }
        if (isMp4Audio)
        {
            var actualPath = Path.ChangeExtension(path, ".m4a");
            File.Move(path, actualPath, overwrite: true);
            path = actualPath;
        }
        return (new Uri(path).AbsoluteUri, path);
    }

    private async Task EncodeSilkAsync(PluginConfig config, ProviderRecordBuildRequest request, string outputSilkPath, int silkRate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workDirectory = MyParserRuntime.CreateTempDirectory();
        try
        {
            Directory.CreateDirectory(workDirectory);
            var tempSilkPath = Path.Combine(workDirectory, request.PlatformId + "_" + Guid.NewGuid().ToString("N") + ".silk");
            var encoder = new SilkEncoder(new SilkEncoderOptions
            {
                SampleRate = 24000,
                BitRate = silkRate,
                MaxInternalSampleRate = 24000,
                Tencent = true,
                Complexity = 2,
            });
            var pcmPath = Path.Combine(workDirectory, "audio.pcm");
            await using (var pcm = new FileStream(pcmPath, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.Read, 4096, FileOptions.DeleteOnClose))
            await using (var silk = File.Create(tempSilkPath))
            {
                await DecodeSilkPcmAsync(config, request.LocalAudioPath, pcm, cancellationToken).ConfigureAwait(false);
                await pcm.FlushAsync(cancellationToken).ConfigureAwait(false);
                await Task.Run(() => MappedPcmEncoder.Encode(encoder, pcm, silk, cancellationToken), cancellationToken).ConfigureAwait(false);
                await silk.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(tempSilkPath) || new FileInfo(tempSilkPath).Length == 0)
                throw new InvalidDataException("SILK 编码输出为空。");
            File.Move(tempSilkPath, outputSilkPath, overwrite: true);
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser {request.PlatformDisplayName} SILK 编码完成: input={request.LocalAudioPath}, output={outputSilkPath}, silk_rate={silkRate}, size_kb={new FileInfo(outputSilkPath).Length / 1024d:F1}, encoder=SilkCodec.NET");
        }
        finally
        {
            CleanupEncodingDirectory(workDirectory);
        }
    }

    private static async Task DecodeSilkPcmAsync(PluginConfig config, string path, Stream pcm, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() =>
            {
                using var input = File.OpenRead(path);
                SharpMP4.Audio.ManagedAudioDecoder.DecodeMonoPcm16(input, pcm, 24000, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException
            || error.GetType().FullName == "SharpJaad.AAC.AACException")
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ffmpeg = ResolveFfmpegPath(config);
            if (ffmpeg is null)
                throw new InvalidDataException("当前音频原生解码失败，且未找到 ffmpeg 解码回退程序。", error);
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser 原生音频解码失败，回退 ffmpeg: error={error.Message}");
            pcm.SetLength(0);
            pcm.Position = 0;
            await DecodePcmWithFfmpegAsync(ffmpeg, path, pcm, cancellationToken).ConfigureAwait(false);
        }
        if (pcm.Length == 0 || (pcm.Length & 1) != 0)
            throw new InvalidDataException("音频解码输出为空或 PCM 长度无效。");
    }

    private static async Task DecodePcmWithFfmpegAsync(string ffmpeg, string path, Stream output, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-i", path,
            "-map", "0:a:0", "-vn", "-ac", "1", "-ar", "24000", "-f", "s16le", "-acodec", "pcm_s16le", "pipe:1" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg 启动失败。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
        var errors = DrainAudioDecoderErrorsAsync(process.StandardError);
        try
        {
            try { await Task.WhenAll(copy, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { throw new TimeoutException("音频解码超过 5 分钟。"); }
            var detail = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException("ffmpeg 音频解码失败：" + detail);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await copy.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            await errors.ConfigureAwait(false);
        }
    }

    private static async Task<string> DrainAudioDecoderErrorsAsync(StreamReader reader)
    {
        var tail = new StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            tail.Append(buffer, 0, count);
            if (tail.Length > 4096) tail.Remove(0, tail.Length - 4096);
        }
        return tail.ToString();
    }

    private static void CleanupEncodingDirectory(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The host's independent expiry cleanup remains responsible if a
            // file cannot be removed immediately; never mask the encoding error.
        }
        finally { MyParserRuntime.ForgetTemporaryDirectory(directory); }
    }

    private async Task<(string FileUri, string LocalPath)> DownloadProviderVideoCandidateAsync(
        PluginConfig config,
        ProviderVideoDownloadRequest request,
        string url,
        CancellationToken cancellationToken)
    {
        var maxBytes = config.MaxVideoDownloadMegabytes <= 0
            ? long.MaxValue
            : config.MaxVideoDownloadMegabytes * 1024L * 1024L;
        var dir = MyParserRuntime.CreateTempDirectory();
        Directory.CreateDirectory(dir);
        var extension = string.IsNullOrWhiteSpace(request.FileExtension) ? "mp4" : request.FileExtension.Trim('.');
        var path = Path.Combine(dir, $"{request.FileNamePrefix}_{SanitizeFileName(request.MediaId)}_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.{extension}");
        var segmentCount = Math.Clamp(config.ParallelDownloadThreads, 0, 64);
        var downloadRequest = new HttpRangeDownloadRequest(
            url,
            path,
            request.MediaId,
            maxBytes,
            true,
            1,
            segmentCount,
            (method, range) => request.CreateRequest(method, url, range),
            statusCode => new InvalidOperationException($"HTTP {(int)statusCode}"),
            bytes => new InvalidOperationException($"视频文件过大：{bytes / 1024 / 1024}MB > {config.MaxVideoDownloadMegabytes}MB"),
            () => new InvalidOperationException($"视频文件超过限制：{config.MaxVideoDownloadMegabytes}MB"),
            (index, statusCode) => new InvalidOperationException($"分片 {index} 不支持 Range：HTTP {(int)statusCode}"),
            (index, contentRange) => new InvalidOperationException($"分片 {index} Content-Range 不匹配：{contentRange}"),
            (index, copied, expected) => new InvalidOperationException($"分片 {index} 大小不匹配：{copied} != {expected}"),
            (total, expected) => new InvalidOperationException($"分片合并大小不一致：{total} != {expected}"),
            ex => global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser {request.PlatformDisplayName} 下载进度: {request.IdentifierName}={request.MediaId}, 并发下载失败，回退普通下载：{ex.Message}"),
            config.HttpProxy);

        var total = await DownloadAsync(downloadRequest, config.LogDownloadProgress, 2, "MyParser", request.IdentifierName, cancellationToken);
        if (total == 0)
        {
            throw new InvalidDataException("下载到空文件");
        }

        await ValidateDownloadedVideoAsync(path, total, request.ValidationKind, cancellationToken);
        return (new Uri(path).AbsoluteUri, path);
    }

    private static string SanitizeFileName(string value)
    {
        return SanitizeFileName(value, null);
    }

    private static string SanitizeFileName(string value, int? maxLength)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            value = value.Replace(c, '_');
        }

        value = value.ReplaceLineEndings(" ").Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(value))
        {
            value = "media";
        }

        return maxLength is > 0 && value.Length > maxLength.Value ? value[..maxLength.Value] : value;
    }

    private static long GetMaxBytes(PluginConfig config)
    {
        return config.MaxVideoDownloadMegabytes <= 0
            ? long.MaxValue
            : config.MaxVideoDownloadMegabytes * 1024L * 1024L;
    }

    private static long? EstimateTotalBytes(long? videoBytes, long? audioBytes)
    {
        return videoBytes is null || audioBytes is null ? null : videoBytes.Value + audioBytes.Value;
    }

    private static bool IsWithinLimit(long? bytes, long maxBytes)
    {
        return maxBytes == long.MaxValue || bytes is null || bytes <= maxBytes;
    }

    private static void ThrowMuxedTooLarge(ProviderMuxedVideoDownloadRequest request, MuxedStreamProbe video, MuxedStreamProbe audio, long? estimated, long maxBytes)
    {
        var limitText = maxBytes == long.MaxValue ? "无限制" : FormatSize(maxBytes);
        throw new InvalidOperationException($"{request.PlatformDisplayName} 视频文件过大：视频流={FormatSize(video.EstimatedBytes)}, 音频流={FormatSize(audio.EstimatedBytes)}, 预估合计={FormatSize(estimated)}, 限制={limitText}");
    }

    private static string FormatSize(long? bytes)
    {
        return bytes is null ? "未知" : $"{bytes.Value / 1024d / 1024d:F2}MB";
    }

    private static bool IsNonRetriableDownloadError(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is OutOfMemoryException)
            {
                return true;
            }

            if (current is IOException && current.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (current is InvalidOperationException
                && (current.Message.Contains("文件过大", StringComparison.OrdinalIgnoreCase)
                    || current.Message.Contains("文件超过限制", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task MuxAsync(PluginConfig config, string videoPath, string audioPath, string outputPath, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => SharpMp4MediaService.Mux(videoPath, audioPath, outputPath), cancellationToken).ConfigureAwait(false);
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser SharpMP4 音视频合并完成: output={outputPath}");
            return;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Warning($"MyParser SharpMP4 音视频合并失败，回退 ffmpeg: error={ex.Message}");
        }

        var ffmpeg = ResolveFfmpegPath(config)
                     ?? throw new InvalidOperationException("SharpMP4 无法合并当前音视频流，且未找到 ffmpeg 回退程序。请配置 FfmpegPath 或将 ffmpeg 加入 PATH。");
        await MuxWithFfmpegAsync(ffmpeg, videoPath, audioPath, outputPath, cancellationToken).ConfigureAwait(false);
    }

    private static async Task MuxWithFfmpegAsync(string ffmpeg, string videoPath, string audioPath, string outputPath, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(audioPath);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("1:a:0");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outputPath);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg 启动失败。");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            // Observe redirected-read cancellation before propagating it.
            try { await Task.WhenAll(stdoutTask, stderrTask); }
            catch (OperationCanceledException) { }
            throw;
        }
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            if (detail.Length > 2000)
            {
                detail = detail[^2000..];
            }

            throw new InvalidOperationException("ffmpeg 合并失败：" + detail);
        }
    }

    private static async Task ValidateMuxedVideoAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 1024)
        {
            throw new InvalidDataException("音视频合并输出文件为空或过小。");
        }

        await using var file = File.OpenRead(path);
        var header = new byte[Math.Min(4096, (int)Math.Min(file.Length, 4096))];
        var read = await file.ReadAsync(header, cancellationToken);
        var ascii = Encoding.ASCII.GetString(header, 0, read);
        if (!ascii.Contains("ftyp", StringComparison.Ordinal))
        {
            throw new InvalidDataException("音视频合并输出文件不像 MP4，可能合并失败。");
        }
    }

    internal static string? ResolveFfmpegPath(PluginConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.FfmpegPath) && File.Exists(config.FfmpegPath))
        {
            return config.FfmpegPath;
        }

        var executableName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, executableName),
            Path.Combine(AppContext.BaseDirectory, "vendor", "ffmpeg", "bin", executableName),
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return OperatingSystem.IsWindows()
            ? FindOnPath("ffmpeg.exe") ?? FindOnPath("ffmpeg")
            : FindOnPath("ffmpeg") ?? FindOnPath("ffmpeg.exe");
    }

    private static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var dir in path.Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // ignore invalid PATH entries
            }
        }

        return null;
    }

    private static string GetAvailableOutputPath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        return Path.Combine(directory, $"{name}_{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}{extension}");
    }

    private static async Task ValidateDownloadedVideoAsync(
        string path,
        long totalBytes,
        ProviderVideoValidationKind validationKind,
        CancellationToken cancellationToken)
    {
        if (validationKind == ProviderVideoValidationKind.None)
        {
            return;
        }

        if (totalBytes < 1024)
        {
            throw new InvalidDataException($"下载文件过小：{totalBytes} bytes");
        }

        await using var file = File.OpenRead(path);
        var header = new byte[Math.Min(4096, (int)Math.Min(file.Length, 4096))];
        var read = await file.ReadAsync(header, cancellationToken);
        var ascii = Encoding.ASCII.GetString(header, 0, read);
        var isMp4 = ascii.Contains("ftyp", StringComparison.Ordinal);
        var isWebM = ascii.Contains("webm", StringComparison.OrdinalIgnoreCase);
        var valid = validationKind switch
        {
            ProviderVideoValidationKind.Mp4 => isMp4,
            ProviderVideoValidationKind.Mp4OrWebM => isMp4 || isWebM,
            _ => true,
        };

        if (valid)
        {
            return;
        }

        var sample = ascii.ReplaceLineEndings(" ");
        if (sample.Length > 120)
        {
            sample = sample[..120];
        }

        throw new InvalidDataException($"下载文件不像视频，可能是风控页或错误内容：{sample}");
    }

    private sealed record MuxedStreamProbe(ProviderMuxedMediaStream Stream, string Url, long? EstimatedBytes);
}
