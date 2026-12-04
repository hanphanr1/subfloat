namespace SubFloat.Core.Audio;

internal static class WavFormat
{
    public const ushort Extensible = 0xfffe;
    public static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    public static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    public static int BytesPerSample(WavEncoding encoding) => encoding switch
    {
        WavEncoding.Pcm16 => sizeof(short),
        WavEncoding.Float32 => sizeof(float),
        _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };
}
