using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using SilkCodec.NET;

namespace Shirobot.Plugin.MyParser.Downloading;

/// <summary>Provides a temporary PCM file to the codec without retaining a full-track managed array.</summary>
internal static class MappedPcmEncoder
{
    public static unsafe void Encode(SilkEncoder encoder, FileStream pcm, Stream silk,
        long offset, int length, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (offset < 0 || length <= 0 || (offset & 1) != 0 || (length & 1) != 0 || offset > pcm.Length - length)
            throw new InvalidDataException("PCM 编码范围无效。");
        using var mapping = MemoryMappedFile.CreateFromFile(pcm, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, leaveOpen: true);
        using var view = mapping.CreateViewAccessor(offset, length, MemoryMappedFileAccess.Read);
        byte* pointer = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        try
        {
            var bytes = new ReadOnlySpan<byte>(pointer + view.PointerOffset, length);
            using var output = new CancellationCheckingWriteStream(silk, cancellationToken);
            if (BitConverter.IsLittleEndian)
                encoder.Encode(MemoryMarshal.Cast<byte, short>(bytes), output);
            else
            {
                var samples = new short[length / 2];
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(i * 2, 2));
                encoder.Encode(samples, output);
            }
        }
        finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
    }
}
