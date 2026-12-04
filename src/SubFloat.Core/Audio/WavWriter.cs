using System.Buffers.Binary;

namespace SubFloat.Core.Audio;

public static class WavWriter
{
    /// <summary>Writes a PCM16 or float32 RIFF/WAVE file from whole interleaved float frames.</summary>
    /// <remarks>The stream stays open. Its position advances past the file.</remarks>
    public static void Write(Stream stream, AudioFormat format, WavEncoding encoding, ReadOnlySpan<float> interleaved)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(format);
        if (interleaved.Length % format.Channels != 0)
        {
            throw new ArgumentException("Samples must contain whole interleaved frames.", nameof(interleaved));
        }

        int sampleSize = WavFormat.BytesPerSample(encoding);
        WriteHeader(stream, format, encoding, interleaved.Length, sampleSize);
        Span<byte> buffer = stackalloc byte[4096];
        while (!interleaved.IsEmpty)
        {
            int count = Math.Min(interleaved.Length, buffer.Length / sampleSize);
            for (int i = 0; i < count; i++)
            {
                Span<byte> sample = buffer[(i * sampleSize)..];
                if (encoding == WavEncoding.Pcm16)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(sample, Pcm16.FromFloat(interleaved[i]));
                }
                else
                {
                    BinaryPrimitives.WriteSingleLittleEndian(sample, interleaved[i]);
                }
            }

            stream.Write(buffer[..(count * sampleSize)]);
            interleaved = interleaved[count..];
        }
    }

    private static void WriteHeader(Stream stream, AudioFormat format, WavEncoding encoding, int sampleCount, int sampleSize)
    {
        bool isFloat = encoding == WavEncoding.Float32;
        bool extensible = format.Channels > 2 || format.ChannelMask != (format.Channels == 1 ? 0x4u : 0x3u);
        int formatSize = extensible ? 40 : isFloat ? 18 : 16;
        int factSize = isFloat ? 12 : 0;
        int headerSize = 12 + 8 + formatSize + factSize + 8;
        int blockSize = format.Channels * sampleSize;
        long dataSize = (long)sampleCount * sampleSize;
        long riffSize = headerSize - 8 + dataSize;
        long byteRate = (long)format.SampleRate * blockSize;
        if (riffSize > uint.MaxValue || byteRate > uint.MaxValue)
        {
            throw new ArgumentException("The audio exceeds RIFF/WAVE size or rate limits.");
        }

        Span<byte> header = stackalloc byte[headerSize];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)riffSize);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], formatSize);

        Span<byte> fields = header.Slice(20, formatSize);
        ushort bits = (ushort)(sampleSize * 8);
        BinaryPrimitives.WriteUInt16LittleEndian(fields, extensible ? WavFormat.Extensible : (ushort)encoding);
        BinaryPrimitives.WriteUInt16LittleEndian(fields[2..], (ushort)format.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(fields[4..], format.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(fields[8..], (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(fields[12..], (ushort)blockSize);
        BinaryPrimitives.WriteUInt16LittleEndian(fields[14..], bits);

        if (extensible)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(fields[16..], 22);
            BinaryPrimitives.WriteUInt16LittleEndian(fields[18..], bits);
            BinaryPrimitives.WriteUInt32LittleEndian(fields[20..], format.ChannelMask);
            Guid subFormat = isFloat ? WavFormat.FloatSubFormat : WavFormat.PcmSubFormat;
            subFormat.TryWriteBytes(fields[24..]);
        }
        else if (isFloat)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(fields[16..], 0);
        }

        Span<byte> tail = header[(20 + formatSize)..];
        if (isFloat)
        {
            "fact"u8.CopyTo(tail);
            BinaryPrimitives.WriteInt32LittleEndian(tail[4..], sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(tail[8..], sampleCount / format.Channels);
            tail = tail[factSize..];
        }

        "data"u8.CopyTo(tail);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[4..], (uint)dataSize);
        stream.Write(header);
    }
}
