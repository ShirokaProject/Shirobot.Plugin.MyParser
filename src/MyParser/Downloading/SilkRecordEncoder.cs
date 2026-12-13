using SilkCodec.NET;

namespace Shirobot.Plugin.MyParser.Downloading;

internal static class SilkRecordEncoder
{
    public static async Task<IReadOnlyList<ProviderRecordVariant>> EncodeAsync(
        FileStream pcm, string directory, string baseName, int? maxSegmentSeconds,
        CancellationToken cancellationToken)
    {
        if (maxSegmentSeconds is <= 0) throw new ArgumentOutOfRangeException(nameof(maxSegmentSeconds));
        if (pcm.Length <= 0 || (pcm.Length & 1) != 0) throw new InvalidDataException("PCM 长度无效。");
        const int sampleRate = 24000;
        const int bitRate = 35000;
        var segmentBytes = maxSegmentSeconds is { } seconds
            ? checked(seconds * sampleRate * sizeof(short))
            : checked((int)pcm.Length);
        var variants = new List<ProviderRecordVariant>();
        for (long offset = 0; offset < pcm.Length; offset += segmentBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var suffix = maxSegmentSeconds is null ? "" : $"_{offset / segmentBytes + 1:D3}";
            var path = Path.Combine(directory, $"{baseName}_pc_{sampleRate}_{bitRate}_silkcodecnet_122{suffix}.silk");
            var encoder = new SilkEncoder(new SilkEncoderOptions
            {
                SampleRate = sampleRate,
                BitRate = bitRate,
                MaxInternalSampleRate = sampleRate,
                PacketLengthMilliseconds = 20,
                Tencent = true,
                Complexity = 2,
            });
            var length = checked((int)Math.Min(segmentBytes, pcm.Length - offset));
            await using (var silk = File.Create(path))
            {
                await Task.Run(() => MappedPcmEncoder.Encode(encoder, pcm, silk, offset, length, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                await silk.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            if (new FileInfo(path).Length == 0) throw new InvalidDataException("SILK 编码输出为空。");
            variants.Add(new ProviderRecordVariant("pc-best" + suffix, "语音" + suffix,
                $"pcm_rate={sampleRate} silk_rate={bitRate} tencent=true encoder=SilkCodec.NET/1.2.2",
                path, bitRate));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return variants;
    }
}
