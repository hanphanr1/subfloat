using System.Diagnostics.CodeAnalysis;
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
    public static bool TryFromNaudio(WaveFormat waveFormat, [NotNullWhen(true)] out CaptureWaveFormat? format)
    {
        ArgumentNullException.ThrowIfNull(waveFormat);

        if (!TryMapEncodingAndMask(waveFormat, out CaptureSampleEncoding encoding, out uint mask, out _))
        {
            format = null;
            return false;
        }

        if (waveFormat.SampleRate <= 0 || waveFormat.SampleRate > CaptureWaveFormat.MaxSampleRate
            || waveFormat.Channels < 1 || waveFormat.Channels > 8)
        {
            format = null;
            return false;
        }

        var candidate = new CaptureWaveFormat(waveFormat.SampleRate, waveFormat.Channels, encoding, mask);
        if (waveFormat.BlockAlign != candidate.BlockAlign)
        {
            format = null;
            return false;
        }

        format = candidate;
        return true;
    }

    public static CaptureWaveFormat FromNaudio(WaveFormat waveFormat)
    {
        ArgumentNullException.ThrowIfNull(waveFormat);

        if (!TryMapEncodingAndMask(waveFormat, out CaptureSampleEncoding encoding, out uint mask, out string? error))
        {
            throw new AudioFormatNotSupportedException(error!);
        }

        var result = new CaptureWaveFormat(waveFormat.SampleRate, waveFormat.Channels, encoding, mask);
        if (waveFormat.BlockAlign != result.BlockAlign)
        {
            throw new AudioFormatNotSupportedException(
                $"Unsupported padded block alignment {waveFormat.BlockAlign} (expected {result.BlockAlign} for {result.Channels} channels of {result.Encoding}).");
        }

        return result;
    }

    private static bool TryMapEncodingAndMask(
        WaveFormat waveFormat,
        out CaptureSampleEncoding encoding,
        out uint mask,
        out string? error)
    {
        mask = 0;
        if (waveFormat is WaveFormatExtensible extensible)
        {
            mask = unchecked((uint)extensible.ChannelMask);
            if (extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT)
            {
                if (extensible.BitsPerSample != 32)
                {
                    encoding = default;
                    error = $"Unsupported IEEE float bit depth: {extensible.BitsPerSample}.";
                    return false;
                }

                encoding = CaptureSampleEncoding.IeeeFloat32;
                error = null;
                return true;
            }

            if (extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_PCM)
            {
                return TryMapPcmBitDepth(extensible.BitsPerSample, out encoding, out error);
            }

            encoding = default;
            error = $"Unsupported extensible audio subformat '{extensible.SubFormat}'.";
            return false;
        }

        if (waveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            if (waveFormat.BitsPerSample != 32)
            {
                encoding = default;
                error = $"Unsupported IEEE float bit depth: {waveFormat.BitsPerSample}.";
                return false;
            }

            encoding = CaptureSampleEncoding.IeeeFloat32;
            error = null;
            return true;
        }

        if (waveFormat.Encoding == WaveFormatEncoding.Pcm)
        {
            return TryMapPcmBitDepth(waveFormat.BitsPerSample, out encoding, out error);
        }

        encoding = default;
        error = $"Unsupported wave encoding '{waveFormat.Encoding}' ({waveFormat.BitsPerSample}-bit).";
        return false;
    }

    private static bool TryMapPcmBitDepth(int bitsPerSample, out CaptureSampleEncoding encoding, out string? error)
    {
        switch (bitsPerSample)
        {
            case 16:
                encoding = CaptureSampleEncoding.Pcm16;
                error = null;
                return true;
            case 24:
                encoding = CaptureSampleEncoding.Pcm24;
                error = null;
                return true;
            case 32:
                encoding = CaptureSampleEncoding.Pcm32;
                error = null;
                return true;
            case 8:
                encoding = CaptureSampleEncoding.Pcm8;
                error = null;
                return true;
            default:
                encoding = default;
                error = $"Unsupported PCM bit depth: {bitsPerSample}.";
                return false;
        }
    }
}
