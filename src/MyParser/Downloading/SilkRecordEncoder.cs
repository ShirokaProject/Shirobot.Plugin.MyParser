using SilkCodec.NET;

namespace Shirobot.Plugin.MyParser.Downloading;

internal static class SilkRecordEncoder
{
    public static async Task<IReadOnlyList<ProviderRecordVariant>> EncodeAsync(
        FileStream pcm, string directory, string baseName, int? maxSegmentSeconds,
        bool includeMobileBest, CancellationToken cancellationToken)
    {
        if (maxSegmentSeconds is <= 0) throw new ArgumentOutOfRangeException(nameof(maxSegmentSeconds));
        if (pcm.Length <= 0 || (pcm.Length & 1) != 0) throw new InvalidDataException("PCM 长度无效。");
        const int sampleRate = 24000;
        var segmentBytes = maxSegmentSeconds is { } seconds
            ? checked(seconds * sampleRate * sizeof(short))
            : checked((int)pcm.Length);
        var variants = new List<ProviderRecordVariant>();
        var profiles = new List<(string Id, string Name, int BitRate)> { ("pc", "电脑最优", 48000) };
        if (includeMobileBest) profiles.Add(("mobile", "手机最优", 96000));
        foreach (var profile in profiles)
        {
            for (long offset = 0; offset < pcm.Length; offset += segmentBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var suffix = maxSegmentSeconds is null ? "" : $"_{offset / segmentBytes + 1:D3}";
                var path = Path.Combine(directory, $"{baseName}_{profile.Id}_{sampleRate}_{profile.BitRate}_silkcodecnet_122{suffix}.silk");
                var encoder = new SilkEncoder(new SilkEncoderOptions
                {
                    SampleRate = sampleRate,
                    BitRate = profile.BitRate,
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
                variants.Add(new ProviderRecordVariant(profile.Id + "-best" + suffix, profile.Name + suffix,
                    $"pcm_rate={sampleRate} silk_rate={profile.BitRate} tencent=true encoder=SilkCodec.NET/1.2.2",
                    path, profile.BitRate));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return variants;
    }
}
