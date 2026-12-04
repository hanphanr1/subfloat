using System.Numerics;

namespace SubFloat.Core.Audio;

/// <summary>Sample rate and channel layout of an interleaved audio stream.</summary>
public sealed record AudioFormat
{
    public const int CaptionSampleRate = 16_000;
    public const int CaptionFrameSize = 320;

    public static AudioFormat Caption { get; } = new(CaptionSampleRate, 1);

    public AudioFormat(int sampleRate, int channels, uint channelMask = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channels, 8);

        const uint knownSpeakers = 0x3ffff;
        if (channelMask != 0 && ((channelMask & ~knownSpeakers) != 0 || BitOperations.PopCount(channelMask) != channels))
        {
            throw new ArgumentException("The speaker mask must specify one position for each channel.", nameof(channelMask));
        }

        SampleRate = sampleRate;
        Channels = channels;
        ChannelMask = channelMask == 0 ? DefaultChannelMask(channels) : channelMask;
    }

    public int SampleRate { get; }

    public int Channels { get; }

    /// <summary>WAVE speaker mask. Interleaved channels follow the order of the set bits, lowest first.</summary>
    public uint ChannelMask { get; }

    private static uint DefaultChannelMask(int channels) => channels switch
    {
        1 => 0x4, // Front center
        2 => 0x3, // Front left and right
        3 => 0x7, // Stereo with center
        4 => 0x33, // Quadraphonic
        5 => 0x37, // Quadraphonic with center
        6 => 0x3f, // 5.1 with back speakers
        7 => 0x70f, // 6.1 with back center and side speakers
        8 => 0x63f, // 7.1 with back and side speakers
        _ => throw new ArgumentOutOfRangeException(nameof(channels)),
    };
}
