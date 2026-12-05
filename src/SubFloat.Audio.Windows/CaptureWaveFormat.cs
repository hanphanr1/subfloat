using System.Numerics;
using NAudio.Wave;
using SubFloat.Core.Audio;

namespace SubFloat.Audio.Windows;

/// <summary>Raw sample encodings accepted from Windows WASAPI capture streams.</summary>
public enum CaptureSampleEncoding
{
    IeeeFloat32,
    Pcm16,
    Pcm24,
    Pcm32,
    Pcm8,
}

/// <summary>Validated raw capture format reported by a Windows audio endpoint.</summary>
public sealed record CaptureWaveFormat
{
    /// <summary>Maximum sample rate accepted by the Core resampler.</summary>
    public const int MaxSampleRate = 384_000;

    private const uint KnownSpeakerMask = 0x3ffff;

    public CaptureWaveFormat(
        int sampleRate,
        int channels,
        CaptureSampleEncoding encoding,
        uint channelMask = 0)
    {
        if (sampleRate <= 0 || sampleRate > MaxSampleRate)
        {
            throw new AudioFormatNotSupportedException(
                $"Sample rate {sampleRate} Hz is outside the supported 1..{MaxSampleRate} Hz range.");
        }

        if (channels < 1 || channels > 8)
        {
            throw new AudioFormatNotSupportedException(
                $"Channel count {channels} is outside the supported 1..8 range.");
        }

        SampleRate = sampleRate;
        Channels = channels;
        Encoding = encoding;
        BytesPerSample = encoding switch
        {
            CaptureSampleEncoding.IeeeFloat32 => 4,
            CaptureSampleEncoding.Pcm16 => 2,
            CaptureSampleEncoding.Pcm24 => 3,
            CaptureSampleEncoding.Pcm32 => 4,
            CaptureSampleEncoding.Pcm8 => 1,
            _ => throw new AudioFormatNotSupportedException($"Unsupported sample encoding '{encoding}'."),
        };

        // Some drivers report a zero or vendor-specific speaker mask; fall back to AudioFormat's default layout.
        ChannelMask = channelMask != 0
            && (channelMask & ~KnownSpeakerMask) == 0
            && BitOperations.PopCount(channelMask) == channels
            ? channelMask
            : 0;

        AudioFormat = new AudioFormat(sampleRate, channels, ChannelMask);
    }

    public int SampleRate { get; }

    public int Channels { get; }

    public CaptureSampleEncoding Encoding { get; }

    /// <summary>Sanitised WAVE speaker mask (0 when the default layout for <see cref="Channels"/> is used).</summary>
    public uint ChannelMask { get; }

    public int BytesPerSample { get; }

    public int BlockAlign => Channels * BytesPerSample;

    public AudioFormat AudioFormat { get; }
}

/// <summary>Maps NAudio <see cref="WaveFormat"/> descriptors to <see cref="CaptureWaveFormat"/>.</summary>
internal static class WaveFormatMapper
{
    public static CaptureWaveFormat FromNaudio(WaveFormat waveFormat)
    {
        ArgumentNullException.ThrowIfNull(waveFormat);

        CaptureSampleEncoding encoding;
        uint mask = 0;

        if (waveFormat is WaveFormatExtensible extensible)
        {
            mask = unchecked((uint)extensible.ChannelMask);
            if (extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT)
            {
                if (extensible.BitsPerSample != 32)
                {
                    throw new AudioFormatNotSupportedException(
                        $"Unsupported IEEE float bit depth: {extensible.BitsPerSample}.");
                }

                encoding = CaptureSampleEncoding.IeeeFloat32;
            }
            else if (extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_PCM)
            {
                encoding = MapPcmBitDepth(extensible.BitsPerSample);
            }
            else
            {
                throw new AudioFormatNotSupportedException(
                    $"Unsupported extensible audio subformat '{extensible.SubFormat}'.");
            }
        }
        else if (waveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            if (waveFormat.BitsPerSample != 32)
            {
                throw new AudioFormatNotSupportedException(
                    $"Unsupported IEEE float bit depth: {waveFormat.BitsPerSample}.");
            }

            encoding = CaptureSampleEncoding.IeeeFloat32;
        }
        else if (waveFormat.Encoding == WaveFormatEncoding.Pcm)
        {
            encoding = MapPcmBitDepth(waveFormat.BitsPerSample);
        }
        else
        {
            throw new AudioFormatNotSupportedException(
                $"Unsupported wave encoding '{waveFormat.Encoding}' ({waveFormat.BitsPerSample}-bit).");
        }

        var result = new CaptureWaveFormat(waveFormat.SampleRate, waveFormat.Channels, encoding, mask);
        if (waveFormat.BlockAlign != result.BlockAlign)
        {
            throw new AudioFormatNotSupportedException(
                $"Unsupported padded block alignment {waveFormat.BlockAlign} (expected {result.BlockAlign} for {result.Channels} channels of {result.Encoding}).");
        }

        return result;
    }

    private static CaptureSampleEncoding MapPcmBitDepth(int bitsPerSample) => bitsPerSample switch
    {
        16 => CaptureSampleEncoding.Pcm16,
        24 => CaptureSampleEncoding.Pcm24,
        32 => CaptureSampleEncoding.Pcm32,
        8 => CaptureSampleEncoding.Pcm8,
        _ => throw new AudioFormatNotSupportedException($"Unsupported PCM bit depth: {bitsPerSample}."),
    };
}
