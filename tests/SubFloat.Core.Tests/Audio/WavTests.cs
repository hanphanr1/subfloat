using System.Buffers.Binary;
using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.Core.Tests.Audio;

public sealed class WavTests
{
    [Theory]
    [InlineData(WavEncoding.Pcm16, 2)]
    [InlineData(WavEncoding.Float32, 2)]
    [InlineData(WavEncoding.Pcm16, 6)]
    [InlineData(WavEncoding.Float32, 6)]
    public void Round_trips_whole_interleaved_frames(WavEncoding encoding, int channels)
    {
        var format = new AudioFormat(44_100, channels, channels == 6 ? 0x60fu : 0);
        float[] input = TestSignals.Sweep(format.SampleRate, 1_011 * channels, 100, 8_000);
        input[0] = -1;
        input[1] = 1;
        using var stream = new MemoryStream();
        WavWriter.Write(stream, format, encoding, input);
        stream.Position = 0;

        var reader = new WavReader(stream);
        Assert.Equal(format, reader.Format);
        Assert.Equal(encoding, reader.Encoding);
        Assert.Equal(1_011, reader.FrameCount);
        Assert.Equal(1_011, reader.RemainingFrames);

        var output = new float[input.Length + channels];
        Assert.Throws<ArgumentException>(() => reader.ReadFrames(output.AsSpan(0, channels - 1)));
        Assert.Equal(7, reader.ReadFrames(output.AsSpan(0, 7 * channels)));
        Assert.Equal(1_004, reader.RemainingFrames);
        Assert.Equal(1_004, reader.ReadFrames(output.AsSpan(7 * channels)));
        Assert.Equal(0, reader.ReadFrames(output));
        Assert.Equal(0, reader.RemainingFrames);

        float[] expected = encoding == WavEncoding.Float32 ? input : Array.ConvertAll(input, sample => Pcm16.ToFloat(Pcm16.FromFloat(sample)));
        Assert.Equal(expected, output[..input.Length]);
        Assert.All(output[input.Length..], sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void Writes_canonical_pcm16_header_and_little_endian_samples()
    {
        using var stream = new MemoryStream();
        WavWriter.Write(stream, AudioFormat.Caption, WavEncoding.Pcm16, [-1, 0.5f]);

        byte[] expected = Convert.FromHexString(
            "524946462800000057415645" +
            "666D74201000000001000100803E0000007D000002001000" +
            "646174610400000000800040");
        Assert.Equal(expected, stream.ToArray());
    }

    [Fact]
    public void Writes_float_fact_chunk_with_frame_count_per_channel()
    {
        using var stream = new MemoryStream();
        WavWriter.Write(stream, new AudioFormat(48_000, 2), WavEncoding.Float32, [0f, -1f, 1f, 0f]);
        byte[] output = stream.ToArray();

        Assert.Equal((uint)(output.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4)));
        Assert.Equal(18u, BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(16)));
        Assert.Equal((ushort)3, BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(20)));
        Assert.Equal("fact"u8.ToArray(), output[38..42]);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(46)));
    }

    [Fact]
    public void Reads_a_nonseekable_stream_with_padded_metadata_and_short_reads()
    {
        using var stream = new NonSeekableWave(CreatePcmWave());
        var reader = new WavReader(stream);
        var output = new float[3];

        Assert.Equal(AudioFormat.Caption, reader.Format);
        Assert.Equal(2, reader.FrameCount);
        Assert.Equal(2, reader.ReadFrames(output));
        Assert.Equal(new float[] { -1, 32767f / 32768f, 0 }, output);
    }

    [Theory]
    [InlineData(0, 0u)] // Missing RIFF signature
    [InlineData(4, 2u)] // Container shorter than its form type
    [InlineData(4, 52u)] // Container extends past end of stream
    [InlineData(16, uint.MaxValue)] // Metadata extends past container
    [InlineData(26, 15u)] // Short format chunk
    [InlineData(30, 0x00010006u)] // Unsupported encoding
    [InlineData(30, 0x00000001u)] // Zero channels
    [InlineData(34, 0u)] // Zero sample rate
    [InlineData(38, 1u)] // Inconsistent byte rate
    [InlineData(42, 0x00100001u)] // Inconsistent block alignment
    [InlineData(46, 0u)] // Missing data chunk
    [InlineData(50, 3u)] // Data has a partial sample frame
    [InlineData(50, 6u)] // Data extends past container
    public void Malformed_header_throws_a_typed_error(int offset, uint value)
    {
        byte[] bytes = CreatePcmWave();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
        using var stream = new MemoryStream(bytes);

        Assert.Throws<WavFormatException>(() => new WavReader(stream));
    }

    [Fact]
    public void Truncated_streaming_audio_throws_a_typed_error()
    {
        using var stream = new NonSeekableWave(CreatePcmWave()[..^1]);
        var reader = new WavReader(stream);
        var output = new float[2];

        Assert.Throws<WavFormatException>(() => reader.ReadFrames(output));
        Assert.Throws<InvalidOperationException>(() => reader.ReadFrames(output));
    }

    [Fact]
    public void Stream_io_failure_after_partial_output_faults_reader_and_allows_stream_disposal()
    {
        using var source = new MemoryStream();
        WavWriter.Write(source, AudioFormat.Caption, WavEncoding.Pcm16, new float[3_000]);
        byte[] wavBytes = source.ToArray();

        // Fail after the header (44 bytes) plus one full 4,096-byte internal read chunk (2,048 PCM16 samples).
        using var stream = new FailingAfterBytesStream(wavBytes, failAfterBytes: 44 + 4_096);
        var reader = new WavReader(stream);
        var output = new float[3_000];

        Assert.Throws<IOException>(() => reader.ReadFrames(output));
        Assert.Throws<InvalidOperationException>(() => reader.ReadFrames(output));
    }

    [Fact]
    public void Supports_an_empty_wave()
    {
        using var stream = new MemoryStream();
        WavWriter.Write(stream, AudioFormat.Caption, WavEncoding.Float32, []);
        stream.Position = 0;

        var reader = new WavReader(stream);
        Assert.Equal(0, reader.FrameCount);
        Assert.Equal(0, reader.ReadFrames(new float[1]));
    }

    private static byte[] CreatePcmWave() => Convert.FromHexString(
        "524946463200000057415645" + // RIFF WAVE, 50 bytes
        "4A554E4B010000007F00" + // Odd-length JUNK with padding
        "666D74201000000001000100803E0000007D000002001000" + // Mono 16 kHz PCM16
        "64617461040000000080FF7F");

    private sealed class NonSeekableWave(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 3)]);

        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }

    private sealed class FailingAfterBytesStream(byte[] bytes, int failAfterBytes) : MemoryStream(bytes)
    {
        private int totalRead;

        public override int Read(Span<byte> buffer)
        {
            if (totalRead >= failAfterBytes)
            {
                throw new IOException("Simulated stream read failure.");
            }

            int allowed = Math.Min(buffer.Length, failAfterBytes - totalRead);
            int read = base.Read(buffer[..allowed]);
            totalRead += read;
            return read;
        }
    }
}
