using System.Buffers.Binary;

namespace SubFloat.Core.Audio;

/// <summary>Reads PCM16 or float32 RIFF/WAVE audio as interleaved floats.</summary>
/// <remarks>The caller owns the stream. Reads start at its current position and advance in order.</remarks>
public sealed class WavReader
{
    private readonly Stream stream;
    private readonly int sampleSize;
    private bool faulted;

    public WavReader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        this.stream = stream;
        (Format, Encoding, FrameCount) = ReadHeader(stream);
        sampleSize = WavFormat.BytesPerSample(Encoding);
        RemainingFrames = FrameCount;
    }

    public AudioFormat Format { get; }

    public WavEncoding Encoding { get; }

    public long FrameCount { get; }

    public long RemainingFrames { get; private set; }

    /// <summary>Fills the destination with up to its capacity in whole interleaved frames.</summary>
    /// <returns>The number of frames read, or zero at the end of the audio data.</returns>
    /// <remarks>
    /// If a read fails (for example throwing <see cref="WavFormatException"/> on a truncated stream or an
    /// underlying stream I/O exception such as <see cref="IOException"/>), part of <paramref name="destination"/>
    /// may already have been written and this reader is unusable afterwards; subsequent calls throw
    /// <see cref="InvalidOperationException"/>. The caller still owns and may safely dispose the stream.
    /// </remarks>
    public int ReadFrames(Span<float> destination)
    {
        if (faulted)
        {
            throw new InvalidOperationException("This WAVE reader failed on an earlier read and cannot be reused.");
        }

        int channels = Format.Channels;
        if (destination.Length % channels != 0)
        {
            throw new ArgumentException("The destination must hold whole interleaved frames.", nameof(destination));
        }

        int frames = (int)Math.Min(destination.Length / channels, RemainingFrames);
        Span<float> output = destination[..(frames * channels)];
        Span<byte> buffer = stackalloc byte[4096];
        try
        {
            while (!output.IsEmpty)
            {
                int count = Math.Min(output.Length, buffer.Length / sampleSize);
                ReadExactly(stream, buffer[..(count * sampleSize)]);
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> sample = buffer[(i * sampleSize)..];
                    output[i] = Encoding == WavEncoding.Pcm16
                        ? Pcm16.ToFloat(BinaryPrimitives.ReadInt16LittleEndian(sample))
                        : BinaryPrimitives.ReadSingleLittleEndian(sample);
                }

                output = output[count..];
            }
        }
        catch
        {
            faulted = true;
            throw;
        }

        RemainingFrames -= frames;
        return frames;
    }

    private static (AudioFormat Format, WavEncoding Encoding, long FrameCount) ReadHeader(Stream stream)
    {
        Span<byte> header = stackalloc byte[12];
        ReadExactly(stream, header);
        long remaining = (long)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) - 4;
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8) || remaining < 0)
        {
            throw new WavFormatException("Invalid RIFF/WAVE header.");
        }

        if (stream.CanSeek && remaining > stream.Length - stream.Position)
        {
            throw new WavFormatException("The RIFF container extends past the end of the stream.");
        }

        AudioFormat? format = null;
        WavEncoding encoding = default;
        Span<byte> chunk = header[..8];
        while (remaining >= chunk.Length)
        {
            ReadExactly(stream, chunk);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            long paddedSize = (long)size + (size & 1);
            remaining -= chunk.Length + paddedSize;
            if (remaining < 0)
            {
                throw new WavFormatException("A WAVE chunk extends past its RIFF container.");
            }

            ReadOnlySpan<byte> id = chunk[..4];
            if (id.SequenceEqual("data"u8))
            {
                if (format is null)
                {
                    throw new WavFormatException("The WAVE format chunk must precede its audio data.");
                }

                int blockSize = format.Channels * WavFormat.BytesPerSample(encoding);
                if (size % blockSize != 0)
                {
                    throw new WavFormatException("The WAVE data chunk ends with a partial frame.");
                }

                return (format, encoding, size / blockSize);
            }

            if (id.SequenceEqual("fmt "u8))
            {
                if (format is not null)
                {
                    throw new WavFormatException("The WAVE file has more than one format chunk before its audio data.");
                }

                (format, encoding) = ReadFormat(stream, size);
                Skip(stream, paddedSize - size);
            }
            else
            {
                Skip(stream, paddedSize);
            }
        }

        throw new WavFormatException("The WAVE data chunk is missing.");
    }

    private static (AudioFormat Format, WavEncoding Encoding) ReadFormat(Stream stream, uint size)
    {
        if (size < 16 || size == 17)
        {
            throw new WavFormatException("The WAVE format chunk is incomplete.");
        }

        Span<byte> fields = stackalloc byte[(int)Math.Min(size, 40)];
        ReadExactly(stream, fields);

        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(fields);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(fields[2..]);
        uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(fields[4..]);
        uint byteRate = BinaryPrimitives.ReadUInt32LittleEndian(fields[8..]);
        int blockSize = BinaryPrimitives.ReadUInt16LittleEndian(fields[12..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(fields[14..]);
        int extensionSize = size >= 18 ? BinaryPrimitives.ReadUInt16LittleEndian(fields[16..]) : 0;
        if (extensionSize != 0 && (long)extensionSize + 18 > size)
        {
            throw new WavFormatException("The WAVE format extension is incomplete.");
        }

        uint channelMask = 0;
        if (tag == WavFormat.Extensible)
        {
            if (extensionSize < 22 || BinaryPrimitives.ReadUInt16LittleEndian(fields[18..]) != bits)
            {
                throw new WavFormatException("The extensible WAVE format has invalid or unsupported sample precision.");
            }

            channelMask = BinaryPrimitives.ReadUInt32LittleEndian(fields[20..]);
            var subFormat = new Guid(fields[24..40]);
            if (subFormat == WavFormat.PcmSubFormat)
            {
                tag = (ushort)WavEncoding.Pcm16;
            }
            else if (subFormat == WavFormat.FloatSubFormat)
            {
                tag = (ushort)WavEncoding.Float32;
            }
        }

        WavEncoding encoding = (tag, bits) switch
        {
            ((ushort)WavEncoding.Pcm16, 16) => WavEncoding.Pcm16,
            ((ushort)WavEncoding.Float32, 32) => WavEncoding.Float32,
            _ => throw new WavFormatException("Only PCM16 and float32 WAVE data are supported."),
        };

        if (sampleRate > int.MaxValue || blockSize != channels * WavFormat.BytesPerSample(encoding) || byteRate != (long)sampleRate * blockSize)
        {
            throw new WavFormatException("The WAVE format has an invalid rate or block alignment.");
        }

        AudioFormat format;
        try
        {
            format = new AudioFormat((int)sampleRate, channels, channelMask);
        }
        catch (ArgumentException exception)
        {
            throw new WavFormatException("The WAVE format has an invalid sample rate or channel layout.", exception);
        }

        Skip(stream, size - fields.Length);
        return (format, encoding);
    }

    private static void Skip(Stream stream, long count)
    {
        if (count == 0)
        {
            return;
        }

        if (stream.CanSeek)
        {
            stream.Seek(count, SeekOrigin.Current);
            return;
        }

        Span<byte> discard = stackalloc byte[512];
        while (count > 0)
        {
            int length = (int)Math.Min(count, discard.Length);
            ReadExactly(stream, discard[..length]);
            count -= length;
        }
    }

    private static void ReadExactly(Stream stream, Span<byte> destination)
    {
        try
        {
            stream.ReadExactly(destination);
        }
        catch (EndOfStreamException exception)
        {
            throw new WavFormatException("The WAVE stream ended before the declared data was available.", exception);
        }
    }
}
