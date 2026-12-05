using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SubFloat.Core.Audio;

namespace SubFloat.Audio.Windows;

/// <summary>
/// Converts raw WASAPI capture bytes (IEEE float32 or PCM8/16/24/32, 1–8 channels) into 16 kHz mono
/// float32 samples through Core's <see cref="AudioResampler"/>.
/// </summary>
/// <remarks>
/// Bounds: working scratch buffers grow at most once to the largest chunk size (≤ 32 KiB raw input),
/// and the zero-padding buffer for <see cref="DrainTail"/> is fixed at 256 frames. After warm-up,
/// <see cref="Convert"/> and <see cref="DrainTail"/> perform zero per-packet allocations.
/// </remarks>
internal sealed class CaptureFormatConverter
{
    private const int ZeroDrainChunkFrames = 256;
    private const int EstimatedFilterHalfWidth = 48;

    private readonly AudioResampler resampler;
    private readonly float[] zeroInput;
    private float[] floatScratch = [];
    private float[] outputScratch = [];

    public CaptureFormatConverter(CaptureWaveFormat inputFormat)
    {
        ArgumentNullException.ThrowIfNull(inputFormat);
        InputFormat = inputFormat;
        resampler = new AudioResampler(inputFormat.AudioFormat);
        zeroInput = new float[ZeroDrainChunkFrames * inputFormat.Channels];
    }

    public CaptureWaveFormat InputFormat { get; }

    public int PendingOutputCount => resampler.PendingOutputCount;

    public ReadOnlySpan<float> Convert(ReadOnlySpan<byte> rawBytes) => ConvertToMemory(rawBytes).Span;

    public ReadOnlyMemory<float> ConvertToMemory(ReadOnlySpan<byte> rawBytes)
    {
        int blockAlign = InputFormat.BlockAlign;
        int usableBytes = rawBytes.Length - (rawBytes.Length % blockAlign);
        if (usableBytes == 0)
        {
            return ReadOnlyMemory<float>.Empty;
        }

        ReadOnlySpan<byte> aligned = rawBytes[..usableBytes];
        int inputFrames = usableBytes / blockAlign;
        int requiredOutput = resampler.GetOutputCount(inputFrames);
        EnsureOutputScratch(requiredOutput);

        int written;
        switch (InputFormat.Encoding)
        {
            case CaptureSampleEncoding.IeeeFloat32:
                if (BitConverter.IsLittleEndian)
                {
                    written = resampler.Process(MemoryMarshal.Cast<byte, float>(aligned), outputScratch);
                }
                else
                {
                    int sampleCount = inputFrames * InputFormat.Channels;
                    EnsureFloatScratch(sampleCount);
                    for (int i = 0; i < sampleCount; i++)
                    {
                        floatScratch[i] = BinaryPrimitives.ReadSingleLittleEndian(aligned.Slice(i * 4, 4));
                    }

                    written = resampler.Process(floatScratch.AsSpan(0, sampleCount), outputScratch);
                }

                break;

            case CaptureSampleEncoding.Pcm16:
                if (BitConverter.IsLittleEndian)
                {
                    written = resampler.Process(MemoryMarshal.Cast<byte, short>(aligned), outputScratch);
                }
                else
                {
                    int sampleCount = inputFrames * InputFormat.Channels;
                    EnsureFloatScratch(sampleCount);
                    for (int i = 0; i < sampleCount; i++)
                    {
                        short sample = BinaryPrimitives.ReadInt16LittleEndian(aligned.Slice(i * 2, 2));
                        floatScratch[i] = Pcm16.ToFloat(sample);
                    }

                    written = resampler.Process(floatScratch.AsSpan(0, sampleCount), outputScratch);
                }

                break;

            case CaptureSampleEncoding.Pcm24:
                {
                    int sampleCount = inputFrames * InputFormat.Channels;
                    EnsureFloatScratch(sampleCount);
                    for (int i = 0; i < sampleCount; i++)
                    {
                        int byteOffset = i * 3;
                        int raw = (aligned[byteOffset] << 8)
                            | (aligned[byteOffset + 1] << 16)
                            | (aligned[byteOffset + 2] << 24);
                        floatScratch[i] = raw * (1f / 2_147_483_648f);
                    }

                    written = resampler.Process(floatScratch.AsSpan(0, sampleCount), outputScratch);
                    break;
                }

            case CaptureSampleEncoding.Pcm32:
                {
                    int sampleCount = inputFrames * InputFormat.Channels;
                    EnsureFloatScratch(sampleCount);
                    for (int i = 0; i < sampleCount; i++)
                    {
                        int raw = BinaryPrimitives.ReadInt32LittleEndian(aligned.Slice(i * 4, 4));
                        floatScratch[i] = raw * (1f / 2_147_483_648f);
                    }

                    written = resampler.Process(floatScratch.AsSpan(0, sampleCount), outputScratch);
                    break;
                }

            case CaptureSampleEncoding.Pcm8:
                {
                    int sampleCount = inputFrames * InputFormat.Channels;
                    EnsureFloatScratch(sampleCount);
                    for (int i = 0; i < sampleCount; i++)
                    {
                        floatScratch[i] = (aligned[i] - 128) * (1f / 128f);
                    }

                    written = resampler.Process(floatScratch.AsSpan(0, sampleCount), outputScratch);
                    break;
                }

            default:
                throw new AudioFormatNotSupportedException($"Unsupported sample encoding '{InputFormat.Encoding}'.");
        }

        return outputScratch.AsMemory(0, written);
    }

    /// <summary>
    /// Drains the resampler's FIR delay line into output samples by feeding zero frames without closing
    /// the resampler, so subsequent packets continue smoothly with zero allocations.
    /// </summary>
    public ReadOnlySpan<float> DrainTail(out int queuedZeroOutputSamples) =>
        DrainTailToMemory(out queuedZeroOutputSamples).Span;

    public ReadOnlyMemory<float> DrainTailToMemory(out int queuedZeroOutputSamples)
    {
        int targetOutput = resampler.PendingOutputCount;
        if (targetOutput == 0)
        {
            queuedZeroOutputSamples = 0;
            return ReadOnlyMemory<float>.Empty;
        }

        int zeroFrames = InputFormat.SampleRate == AudioFormat.CaptionSampleRate
            ? 0
            : (int)Math.Ceiling(
                EstimatedFilterHalfWidth * Math.Max(1.0, (double)InputFormat.SampleRate / AudioFormat.CaptionSampleRate));

        while (zeroFrames > 0 && resampler.GetOutputCount(zeroFrames) > targetOutput)
        {
            zeroFrames--;
        }

        while (resampler.GetOutputCount(zeroFrames) < targetOutput)
        {
            zeroFrames++;
        }

        if (zeroFrames == 0)
        {
            queuedZeroOutputSamples = resampler.PendingOutputCount;
            return ReadOnlyMemory<float>.Empty;
        }

        EnsureOutputScratch(resampler.GetOutputCount(zeroFrames));
        int totalWritten = 0;
        int remainingFrames = zeroFrames;
        while (remainingFrames > 0)
        {
            int chunkFrames = Math.Min(remainingFrames, ZeroDrainChunkFrames);
            int sampleCount = chunkFrames * InputFormat.Channels;
            int chunkOutput = resampler.GetOutputCount(chunkFrames);
            if (totalWritten + chunkOutput > outputScratch.Length)
            {
                EnsureOutputScratch(totalWritten + chunkOutput);
            }

            totalWritten += resampler.Process(zeroInput.AsSpan(0, sampleCount), outputScratch.AsSpan(totalWritten));
            remainingFrames -= chunkFrames;
        }

        queuedZeroOutputSamples = resampler.PendingOutputCount;
        return outputScratch.AsMemory(0, totalWritten);
    }

    public ReadOnlySpan<float> Flush() => FlushToMemory().Span;

    public ReadOnlyMemory<float> FlushToMemory()
    {
        int pending = resampler.PendingOutputCount;
        if (pending == 0)
        {
            return ReadOnlyMemory<float>.Empty;
        }

        EnsureOutputScratch(pending);
        int written = resampler.Flush(outputScratch);
        return outputScratch.AsMemory(0, written);
    }

    private void EnsureFloatScratch(int required)
    {
        if (floatScratch.Length < required)
        {
            floatScratch = new float[required];
        }
    }

    private void EnsureOutputScratch(int required)
    {
        if (outputScratch.Length < required)
        {
            outputScratch = new float[required];
        }
    }
}
