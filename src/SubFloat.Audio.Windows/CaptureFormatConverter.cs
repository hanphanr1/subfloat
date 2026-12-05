using SubFloat.Core.Audio;

namespace SubFloat.Audio.Windows;

/// <summary>Converts raw WASAPI capture bytes into 16 kHz mono float32 samples through Core's <see cref="AudioResampler"/>.</summary>
internal sealed class CaptureFormatConverter
{
    public CaptureFormatConverter(CaptureWaveFormat inputFormat)
    {
        ArgumentNullException.ThrowIfNull(inputFormat);
        InputFormat = inputFormat;
    }

    public CaptureWaveFormat InputFormat { get; }

    public int PendingOutputCount => throw new NotImplementedException();

    public ReadOnlySpan<float> Convert(ReadOnlySpan<byte> rawBytes) => throw new NotImplementedException();

    public ReadOnlySpan<float> DrainTail(out int queuedZeroOutputSamples) => throw new NotImplementedException();

    public ReadOnlySpan<float> Flush() => throw new NotImplementedException();
}
