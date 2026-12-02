using System.Buffers.Binary;
using NLayer;
using SharpMP4.Audio;
using SharpMP4.Builders;
using SharpMP4.Tracks;
using SkiaSharp;

namespace Shirobot.Plugin.MyParser.Downloading;

/// <summary>Packages a static cover as H.264 with an AAC track, without a native video encoder.</summary>
internal static class SharpMp4StillVideo
{
    private const int MaxEdge = 480;
    private const int VideoTimescale = 1000;
    private const int KeyframeInterval = 4000;

    public static void Encode(string imagePath, string audioPath, string outputPath, CancellationToken cancellationToken)
    {
        using var input = File.OpenRead(audioPath);
        // Douyin playback can return M4A even when saved with an MP3 extension.
        Span<byte> header = stackalloc byte[8];
        var isMp4 = input.ReadAtLeast(header, header.Length, false) == header.Length
            && header[4..].SequenceEqual("ftyp"u8);
        input.Position = 0;

        var (video, picture) = EncodePicture(imagePath, cancellationToken);
        using var output = File.Create(outputPath);
        using var builder = new Mp4Builder(new SingleStreamOutput(output))
        {
            TemporaryStorageFactory = new HostTemporaryStorageFactory(),
        };
        builder.AddTrack(video);
        long videoTime = 0;
        var (duration, timescale) = isMp4
            ? SharpMp4MediaService.CopyAacForStillVideo(input, builder, ExtendVideo, cancellationToken)
            : EncodeMp3(input, builder, ExtendVideo, cancellationToken);
        var end = checked((duration * VideoTimescale + timescale - 1) / timescale);
        if (end > videoTime) WritePicture(checked((int)(end - videoTime)));
        builder.FinalizeMedia();

        void ExtendVideo(long duration, uint timescale)
        {
            var available = checked(duration * VideoTimescale / timescale);
            while (available - videoTime >= KeyframeInterval) WritePicture(KeyframeInterval);
        }

        void WritePicture(int duration)
        {
            builder.ProcessRawSample(video.TrackID, picture, 0, picture.Length, duration, true, 0);
            videoTime += duration;
        }
    }

    private static (long Duration, uint Timescale) EncodeMp3(Stream input, Mp4Builder builder,
        Action<long, uint> extendVideo, CancellationToken cancellationToken)
    {
        using var audio = new MpegFile(input);
        var rate = audio.SampleRate;
        var channels = audio.Channels;
        if (rate is not (44100 or 48000) || channels is not (1 or 2))
            throw new NotSupportedException("静图视频的托管编码仅支持 44.1/48 kHz 单声道或立体声 MP3。");

        var encoder = new ManagedAacEncoder(rate, channels, channels * 64000);
        var track = new AACTrack((byte)channels, (uint)rate, 16);
        builder.AddTrack(track);
        var pcm = new float[ManagedAacEncoder.FrameSamples * channels];
        var aac = new byte[1536];
        long frames = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = 0;
            while (count < pcm.Length)
            {
                var read = audio.ReadSamples(pcm, count, pcm.Length - count);
                if (read == 0) break;
                count += read;
            }
            if (count == 0) break;
            if (count % channels != 0) throw new InvalidDataException("不完整的 MP3 PCM 帧。");
            Array.Clear(pcm, count, pcm.Length - count);
            frames += count / channels;
            extendVideo(frames, (uint)rate);
            WriteAudio();
            if (count < pcm.Length) break;
        }
        if (frames == 0) throw new InvalidDataException("MP3 音轨为空。");
        Array.Clear(pcm);
        WriteAudio(); // Flush the AAC overlap; exclude encoder delay and padding from presentation.
        builder.SetPresentationWindow(track.TrackID, ManagedAacEncoder.FrameSamples, frames);
        return (frames, (uint)rate);

        void WriteAudio()
        {
            var length = encoder.Encode(pcm, aac);
            builder.ProcessRawSample(track.TrackID, aac, 0, length, ManagedAacEncoder.FrameSamples, true, 0);
        }
    }

    private static (H264Track Track, byte[] Picture) EncodePicture(string path, CancellationToken token)
    {
        using var codec = SKCodec.Create(path) ?? throw new InvalidDataException("不支持的封面格式。");
        var info = codec.Info;
        if (info.Width < 1 || info.Height < 1 || (long)info.Width * info.Height > 32_000_000)
            throw new InvalidDataException("封面尺寸超限。");
        using var decoded = SKBitmap.Decode(codec) ?? throw new InvalidDataException("封面解码失败。");
        var scale = Math.Min(1d, MaxEdge / (double)Math.Max(info.Width, info.Height));
        var width = Math.Max(2, (int)(info.Width * scale) & ~1);
        var height = Math.Max(2, (int)(info.Height * scale) & ~1);
        using var resized = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(resized))
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawBitmap(decoded, new SKRect(0, 0, width, height));
        }
        var pixels = resized.Pixels;
        var columns = (width + 15) / 16;
        var rows = (height + 15) / 16;
        var track = new H264Track(VideoTimescale, KeyframeInterval);

        var sps = new Rbsp();
        sps.Bits(66, 8); sps.Bits(0xc0, 8); sps.Bits(30, 8); // Constrained Baseline, level 3.
        sps.Ue(0); sps.Ue(0); sps.Ue(2); sps.Ue(1); sps.Bit(false);
        sps.Ue(columns - 1); sps.Ue(rows - 1); sps.Bit(true); sps.Bit(true);
        var crop = width != columns * 16 || height != rows * 16;
        sps.Bit(crop);
        if (crop) { sps.Ue(0); sps.Ue((columns * 16 - width) / 2); sps.Ue(0); sps.Ue((rows * 16 - height) / 2); }
        sps.Bit(false);
        track.ProcessSample(sps.Nal(0x67), out _, out _);

        var pps = new Rbsp();
        pps.Ue(0); pps.Ue(0); pps.Bit(false); pps.Bit(false);
        pps.Ue(0); pps.Ue(0); pps.Ue(0); pps.Bit(false); pps.Bits(0, 2);
        pps.Ue(0); pps.Ue(0); pps.Ue(0); pps.Bit(false); pps.Bit(false); pps.Bit(false);
        track.ProcessSample(pps.Nal(0x68), out _, out _);

        var slice = new Rbsp();
        slice.Ue(0); slice.Ue(2); slice.Ue(0); slice.Bits(0, 4); slice.Ue(0);
        slice.Bit(false); slice.Bit(false); slice.Ue(0);
        for (var my = 0; my < rows; my++)
        {
            token.ThrowIfCancellationRequested();
            for (var mx = 0; mx < columns; mx++)
            {
                slice.Ue(25); // I_PCM macroblock: raw Y, Cb, Cr in 4:2:0 order.
                slice.Align();
                for (var y = 0; y < 16; y++)
                for (var x = 0; x < 16; x++)
                {
                    var p = Pixel(mx * 16 + x, my * 16 + y);
                    slice.Byte((byte)(16 + ((66 * p.Red + 129 * p.Green + 25 * p.Blue + 128) >> 8)));
                }
                for (var plane = 0; plane < 2; plane++)
                for (var y = 0; y < 16; y += 2)
                for (var x = 0; x < 16; x += 2)
                {
                    var sx = mx * 16 + x;
                    var sy = my * 16 + y;
                    var a = Pixel(sx, sy); var b = Pixel(sx + 1, sy);
                    var c = Pixel(sx, sy + 1); var d = Pixel(sx + 1, sy + 1);
                    var r = a.Red + b.Red + c.Red + d.Red;
                    var g = a.Green + b.Green + c.Green + d.Green;
                    var bl = a.Blue + b.Blue + c.Blue + d.Blue;
                    var chroma = plane == 0 ? -38 * r - 74 * g + 112 * bl : 112 * r - 94 * g - 18 * bl;
                    slice.Byte((byte)(128 + ((chroma + 512) >> 10)));
                }
            }
        }
        var nal = slice.Nal(0x65);
        var packet = new byte[nal.Length + sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(packet, nal.Length);
        nal.CopyTo(packet, sizeof(int));
        return (track, packet);

        SKColor Pixel(int x, int y) => pixels[Math.Min(y, height - 1) * width + Math.Min(x, width - 1)];
    }

    private sealed class Rbsp
    {
        private readonly List<byte> _bytes = [];
        private byte _pending;
        private int _bits;

        public void Bit(bool value)
        {
            _pending = (byte)((_pending << 1) | (value ? 1 : 0));
            if (++_bits != 8) return;
            _bytes.Add(_pending);
            _bits = 0;
            _pending = 0;
        }
        public void Bits(int value, int count)
        {
            for (var bit = count - 1; bit >= 0; bit--) Bit((value & (1 << bit)) != 0);
        }
        public void Ue(int value)
        {
            var count = System.Numerics.BitOperations.Log2((uint)(value + 1));
            Bits(0, count);
            Bits(value + 1, count + 1);
        }
        public void Align() { while (_bits != 0) Bit(false); }
        public void Byte(byte value) => _bytes.Add(value);
        public byte[] Nal(byte header)
        {
            Bit(true);
            Align();
            var output = new List<byte>(_bytes.Count + 1) { header };
            var zeros = 0;
            foreach (var value in _bytes)
            {
                if (zeros == 2 && value <= 3) { output.Add(3); zeros = 0; }
                output.Add(value);
                zeros = value == 0 ? zeros + 1 : 0;
            }
            return output.ToArray();
        }
    }
}
