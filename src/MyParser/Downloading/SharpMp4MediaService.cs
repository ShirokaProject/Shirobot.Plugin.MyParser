using SharpISOBMFF;
using SharpMP4.Builders;
using SharpMP4.Readers;
using SharpMP4.Tracks;

namespace Shirobot.Plugin.MyParser.Downloading;

internal static class SharpMp4MediaService
{
    public static void MuxTransportStream(IEnumerable<string> segmentPaths, string outputPath, CancellationToken cancellationToken)
    {
        IEnumerable<Stream> OpenSegments()
        {
            foreach (var path in segmentPaths)
            {
                using var input = OpenRead(path);
                yield return input;
            }
        }

        using var output = new BufferedStream(new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read));
        MpegTsMuxer.Mux(OpenSegments(), output, cancellationToken, new HostTemporaryStorageFactory());
    }

    public static void Mux(string videoPath, string audioPath, string outputPath)
    {
        using var videoStream = OpenRead(videoPath);
        using var audioStream = OpenRead(audioPath);
        using var outputStream = new BufferedStream(new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read));

        var videoContainer = ReadContainer(videoStream);
        var videoReader = new VideoReader();
        videoReader.Parse(videoContainer);
        var videoTrack = videoReader.GetTracks().FirstOrDefault(track => track.HandlerType == "vide")
                         ?? throw new InvalidDataException("SharpMP4 未在视频输入中找到视频轨道。");
        var videoTrackBox = GetTrackBox(videoContainer, "vide")
                            ?? throw new InvalidDataException("SharpMP4 未在视频输入中找到视频轨道元数据。");
        var videoMetadata = GetTrackMetadata(videoTrackBox, videoTrack);

        var audioContainer = ReadContainer(audioStream);
        var audioReader = new VideoReader();
        audioReader.Parse(audioContainer);
        var audioTrack = audioReader.GetTracks().FirstOrDefault(track => track.HandlerType == "soun")
                         ?? throw new InvalidDataException("SharpMP4 未在音频输入中找到音频轨道。");
        var audioTrackBox = GetTrackBox(audioContainer, "soun")
                            ?? throw new InvalidDataException("SharpMP4 未在音频输入中找到音频轨道元数据。");
        var audioMetadata = GetTrackMetadata(audioTrackBox, audioTrack);

        using var builder = new Mp4Builder(new SingleStreamOutput(outputStream))
        {
            TemporaryStorageFactory = new HostTemporaryStorageFactory(),
        };
        var outputVideoTrack = new PassthroughTrack(videoTrack, videoMetadata);
        var outputAudioTrack = new PassthroughTrack(audioTrack, audioMetadata);
        builder.AddTrack(outputVideoTrack);
        builder.AddTrack(outputAudioTrack);

        CopyInterleavedSamples(
            videoReader,
            videoTrack,
            outputVideoTrack,
            audioReader,
            audioTrack,
            outputAudioTrack,
            builder);
        builder.FinalizeMedia();
    }

    public static void MuxLoopingVideoWithAudio(
        string videoPath,
        string? audioPath,
        string outputPath,
        CancellationToken cancellationToken = default,
        int loopCount = 3)
    {
        using var videoStream = OpenRead(videoPath);
        using var audioStream = audioPath is null ? null : OpenRead(audioPath);
        using var outputStream = new BufferedStream(new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read));
        LoopingVideoAudioMuxer.MuxMixingEmbeddedAudio(videoStream, audioStream, outputStream, cancellationToken, new HostTemporaryStorageFactory(), loopCount);
    }

    public static (long Duration, uint Timescale) CopyAacForStillVideo(Stream input, Mp4Builder builder,
        Action<long, uint> extendVideo, CancellationToken cancellationToken)
    {
        var container = ReadContainer(input);
        var reader = new VideoReader();
        reader.Parse(container);
        var source = reader.GetTracks().OfType<AACTrack>().FirstOrDefault()
            ?? throw new NotSupportedException("静图视频的 MP4 输入没有 AAC 音轨。");
        var movie = container.Children.OfType<MovieBox>().Single();
        var box = movie.Children.OfType<TrackBox>()
            .Single(track => track.Children.OfType<TrackHeaderBox>().Single().TrackID == source.TrackID);
        var metadata = GetTrackMetadata(box, source);
        var target = new PassthroughTrack(source, metadata);
        builder.AddTrack(target);

        var edit = box.Children.OfType<EditBox>().SingleOrDefault()?.Children.OfType<EditListBox>().SingleOrDefault();
        long start = 0, limit = long.MaxValue;
        if (edit is { EntryCount: > 0 })
        {
            if (edit.EntryCount != 1 || edit.MediaTime[0] < 0
                || edit.MediaRateInteger[0] != 1 || edit.MediaRateFraction[0] != 0)
                throw new NotSupportedException("不支持此 AAC 音轨的编辑列表。");
            start = edit.MediaTime[0];
            var movieTimescale = movie.Children.OfType<MovieHeaderBox>().Single().Timescale;
            limit = checked((long)((decimal)edit.EditDuration[0] * metadata.Timescale / movieTimescale));
        }

        long written = 0;
        byte[] buffer = null!;
        while (reader.ReadSample(source.TrackID, ref buffer, out var bytes) is { } sample)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var duration = sample.Duration > 0 ? sample.Duration : metadata.DefaultSampleDuration;
            if (bytes <= 0 || duration <= 0) throw new InvalidDataException("AAC 音轨包含空采样或无效时长。");
            builder.ProcessRawSample(target.TrackID, sample.Data, 0, bytes, duration, sample.IsRandomAccessPoint,
                sample.PTS - sample.DTS);
            written += duration;
            if (written > start) extendVideo(Math.Min(written - start, limit), metadata.Timescale);
        }

        var presented = Math.Min(written - start, limit);
        if (presented <= 0) throw new InvalidDataException("AAC 音轨没有可播放采样。");
        if (edit is { EntryCount: > 0 }) builder.SetPresentationWindow(target.TrackID, start, presented);
        return (presented, metadata.Timescale);
    }

    // Extend the final displayed frame without decoding or re-encoding the video.
    // Decode order can differ from display order for B-frames, so later decoded
    // samples need adjusted composition offsets to retain their original PTS.
    public static void HoldLastFrame(string inputPath, string outputPath, double seconds,
        CancellationToken cancellationToken = default)
    {
        using var input = OpenRead(inputPath);
        var container = ReadContainer(input);
        var reader = new VideoReader();
        reader.Parse(container);
        var video = reader.GetTracks().Single(track => track.HandlerType == "vide");
        var videoId = video.TrackID;
        long finalPts = long.MinValue, finalDts = 0;
        MediaSample? measured;
        while ((measured = reader.ReadSample(videoId, false)) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (measured.PTS >= finalPts) { finalPts = measured.PTS; finalDts = measured.DTS; }
        }
        if (finalPts == long.MinValue) throw new InvalidDataException("Live Photo 视频轨道为空。");
        reader = new VideoReader();
        reader.Parse(container);
        using var output = new BufferedStream(new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read));
        using var builder = new Mp4Builder(new SingleStreamOutput(output))
        {
            TemporaryStorageFactory = new HostTemporaryStorageFactory(),
        };
        var movieTimescale = container.Children.OfType<MovieBox>().Single()
            .Children.OfType<MovieHeaderBox>().Single().Timescale;
        foreach (var track in reader.GetTracks().Where(track => track.HandlerType is "vide" or "soun"))
        {
            var sourceId = track.TrackID;
            var box = GetTrackBox(container, track.HandlerType)!;
            var metadata = GetTrackMetadata(box, track);
            var target = new PassthroughTrack(track, metadata);
            builder.AddTrack(target);
            var hold = track.HandlerType == "vide" ? checked((int)Math.Round(seconds * metadata.Timescale)) : 0;
            long written = 0;
            MediaSample? sample;
            byte[] buffer = null!;
            while ((sample = reader.ReadSample(sourceId, ref buffer, out var bytes)) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var duration = sample.Duration > 0 ? sample.Duration : metadata.DefaultSampleDuration;
                var offset = sample.PTS - sample.DTS;
                if (hold > 0)
                {
                    if (sample.DTS == finalDts) duration = checked(duration + hold);
                    else if (sample.DTS > finalDts) offset -= hold;
                }
                builder.ProcessRawSample(target.TrackID, sample.Data, 0, bytes, duration, sample.IsRandomAccessPoint, offset);
                written += duration;
            }
            // Retain the AAC encoder priming edit so the added pause cannot shift sound.
            var edit = box.Children.OfType<EditBox>().SingleOrDefault()?.Children.OfType<EditListBox>().SingleOrDefault();
            if (track.HandlerType == "soun" && edit is { EntryCount: 1 } && edit.MediaTime[0] >= 0)
            {
                var start = edit.MediaTime[0];
                var duration = Math.Min(written - start,
                    checked((long)((decimal)edit.EditDuration[0] * metadata.Timescale / movieTimescale)) + hold);
                builder.SetPresentationWindow(target.TrackID, start, duration);
            }
        }
        builder.FinalizeMedia();
    }

    public static bool HasEmbeddedAudio(string path)
    {
        using var stream = OpenRead(path);
        return GetTrackBox(ReadContainer(stream), "soun") is not null;
    }

    public static byte[]? ReadEmbeddedCover(string path)
    {
        using var stream = OpenRead(path);
        var container = ReadContainer(stream);
        return FindCover(container.Children);

        static byte[]? FindCover(IEnumerable<Box> boxes)
        {
            foreach (var box in boxes)
            {
                if (box is AppleCoverArtBox)
                {
                    var image = box.Children.OfType<DataBox>().FirstOrDefault(item =>
                        item.DataType is 13 or 14 && item.Data is { Length: > 0 and <= 8 * 1024 * 1024 });
                    if (image is not null) return image.Data;
                }
                else if (box is MovieBox or UserDataBox or AppleItemListBox || IsoStream.ToFourCC(box.FourCC) == "meta")
                {
                    if (FindCover(box.Children) is { } cover) return cover;
                }
            }
            return null;
        }
    }

    public static void Validate(string path)
    {
        using var stream = OpenRead(path);
        var container = ReadContainer(stream);
        var reader = new VideoReader();
        reader.Parse(container);
        if (!reader.GetTracks().Any(track => track.HandlerType == "vide"))
        {
            throw new InvalidDataException("SharpMP4 未在输出文件中找到视频轨道。");
        }
    }

    private static BufferedStream OpenRead(string path)
    {
        return new BufferedStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
    }

    private static Container ReadContainer(Stream stream)
    {
        var container = new Container();
        container.Read(new IsoStream(stream, new HostTemporaryStorageFactory()));
        return container;
    }

    // Each reader reuses one payload buffer; Mp4Builder copies the bytes it is given.
    private static void CopyInterleavedSamples(
        VideoReader videoReader,
        ITrack sourceVideoTrack,
        ITrack outputVideoTrack,
        VideoReader audioReader,
        ITrack sourceAudioTrack,
        ITrack outputAudioTrack,
        Mp4Builder builder)
    {
        byte[] videoBuffer = null!, audioBuffer = null!;
        var videoSample = videoReader.ReadSample(sourceVideoTrack.TrackID, ref videoBuffer, out var videoBytes);
        var audioSample = audioReader.ReadSample(sourceAudioTrack.TrackID, ref audioBuffer, out var audioBytes);

        while (videoSample is not null || audioSample is not null)
        {
            if (audioSample is null
                || videoSample is not null
                && CompareDecodeTime(videoSample, outputVideoTrack.Timescale, audioSample, outputAudioTrack.Timescale) <= 0)
            {
                WriteSample(builder, outputVideoTrack.TrackID, videoSample!, videoBytes);
                videoSample = videoReader.ReadSample(sourceVideoTrack.TrackID, ref videoBuffer, out videoBytes);
            }
            else
            {
                WriteSample(builder, outputAudioTrack.TrackID, audioSample, audioBytes);
                audioSample = audioReader.ReadSample(sourceAudioTrack.TrackID, ref audioBuffer, out audioBytes);
            }
        }
    }

    private static int CompareDecodeTime(MediaSample left, uint leftTimescale, MediaSample right, uint rightTimescale)
    {
        return ((decimal)left.DTS / leftTimescale).CompareTo((decimal)right.DTS / rightTimescale);
    }

    private static void WriteSample(Mp4Builder builder, uint outputTrackId, MediaSample sample, int bytes)
    {
        builder.ProcessRawSample(
            outputTrackId,
            sample.Data,
            0,
            bytes,
            sample.Duration,
            sample.IsRandomAccessPoint,
            sample.PTS - sample.DTS);
    }

    private static TrackBox? GetTrackBox(Container container, string handlerType)
    {
        return container.Children
            .OfType<MovieBox>()
            .SelectMany(movie => movie.Children.OfType<TrackBox>())
            .Where(track => IsoStream.ToFourCC(track.Children.OfType<MediaBox>().Single().Children.OfType<HandlerBox>().Single().HandlerType) == handlerType)
            .FirstOrDefault();
    }

    private static TrackMetadata GetTrackMetadata(TrackBox trackBox, ITrack sourceTrack)
    {
        var media = trackBox.Children.OfType<MediaBox>().Single();
        var sampleTable = media.Children.OfType<MediaInformationBox>().Single()
            .Children.OfType<SampleTableBox>().Single();
        var timeToSample = sampleTable.Children.OfType<TimeToSampleBox>().Single();
        var sampleEntry = sampleTable.Children.OfType<SampleDescriptionBox>().Single().Children.Single();
        var timescale = media.Children.OfType<MediaHeaderBox>().Single().Timescale;
        var defaultSampleDuration = timeToSample.SampleDelta.FirstOrDefault(duration => duration > 0);

        return new TrackMetadata(
            sampleEntry,
            timescale > 0 ? timescale : sourceTrack.Timescale,
            defaultSampleDuration > 0 ? checked((int)defaultSampleDuration) : sourceTrack.DefaultSampleDuration);
    }

    private sealed record TrackMetadata(Box SampleEntry, uint Timescale, int DefaultSampleDuration);

    private sealed class PassthroughTrack : TrackBase
    {
        private readonly ITrack sourceTrack;
        private readonly Box sampleEntry;

        public PassthroughTrack(ITrack sourceTrack, TrackMetadata metadata)
        {
            this.sourceTrack = sourceTrack;
            sampleEntry = metadata.SampleEntry;
            Language = sourceTrack.Language;
            Timescale = metadata.Timescale;
            DefaultSampleDuration = metadata.DefaultSampleDuration;
            CompatibleBrand = sourceTrack.CompatibleBrand;
            DefaultSampleFlags = sourceTrack.DefaultSampleFlags;
        }

        public override string HandlerName => sourceTrack.HandlerName;
        public override string HandlerType => sourceTrack.HandlerType;
        public override string Language { get; set; }

        public override Box CreateSampleEntryBox() => sampleEntry;

        public override void FillTkhdBox(TrackHeaderBox tkhd)
        {
            sourceTrack.FillTkhdBox(tkhd);
        }

        public override ITrack Clone() => new PassthroughTrack(
            sourceTrack,
            new TrackMetadata(sampleEntry, Timescale, DefaultSampleDuration));
    }
}
