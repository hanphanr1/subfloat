using System.Buffers.Binary;
using System.Text;

namespace SubFloat.Engines.Tests.Support;

/// <summary>
/// Builds minimal, spec-accurate synthetic Whisper GGML binary files (~300 KB) for fast unit testing
/// of GGML structural validation, covering real model family headers and crafted corruption cases
/// without committing or duplicating multi-megabyte model weights.
/// </summary>
public static class SyntheticGgmlBuilder
{
    public const uint GgmlMagicLittleEndian = 0x67676d6c;
    public const int StandardVocabTableCount = 50_257;

    public sealed record GgmlHeaderParams(
        int NVocab = 51_865,
        int NAudioCtx = 1_500,
        int NAudioState = 384,
        int NAudioHead = 6,
        int NAudioLayer = 4,
        int NTextCtx = 448,
        int NTextState = 384,
        int NTextHead = 6,
        int NTextLayer = 4,
        int NMels = 80,
        int FType = 1);

    public sealed record TensorSpec(
        string Name,
        int TensorType,
        int[] Dimensions,
        int? OverrideNDims = null,
        int? OverrideNameLen = null,
        int? OverridePayloadBytes = null);

    public static GgmlHeaderParams TinyHeader => new();

    public static GgmlHeaderParams SmallQ5_1Header => new(
        NVocab: 51_865,
        NAudioCtx: 1_500,
        NAudioState: 768,
        NAudioHead: 12,
        NAudioLayer: 12,
        NTextCtx: 448,
        NTextState: 768,
        NTextHead: 12,
        NTextLayer: 12,
        NMels: 80,
        FType: 1009);

    public static GgmlHeaderParams LargeV3TurboQ5_0Header => new(
        NVocab: 51_866,
        NAudioCtx: 1_500,
        NAudioState: 1_280,
        NAudioHead: 20,
        NAudioLayer: 32,
        NTextCtx: 448,
        NTextState: 1_280,
        NTextHead: 20,
        NTextLayer: 4,
        NMels: 128,
        FType: 2008);

    public static TensorSpec[] DefaultTwoTensors =>
    [
        new("encoder.conv1.bias", TensorType: 0 /* F32 */, Dimensions: [4]),
        new("encoder.conv1.weight", TensorType: 1 /* F16 */, Dimensions: [4, 2]),
    ];

    public static TensorSpec[] SmallQ5_1Tensors =>
    [
        new("encoder.conv1.bias", TensorType: 0 /* F32 */, Dimensions: [32]),
        new("encoder.blocks.0.attn.query.weight", TensorType: 7 /* Q5_1 */, Dimensions: [64, 2]),
    ];

    public static TensorSpec[] LargeV3TurboQ5_0Tensors =>
    [
        new("encoder.conv1.bias", TensorType: 0 /* F32 */, Dimensions: [32]),
        new("encoder.blocks.0.attn.query.weight", TensorType: 6 /* Q5_0 */, Dimensions: [64, 2]),
    ];

    public static void WriteModel(
        string path,
        GgmlHeaderParams? header = null,
        int? melRowsOverride = null,
        int melFft = 201,
        int vocabCount = StandardVocabTableCount,
        IReadOnlyList<TensorSpec>? tensors = null,
        int trailingGarbageBytes = 0)
    {
        GgmlHeaderParams hp = header ?? TinyHeader;
        IReadOnlyList<TensorSpec> tensorList = tensors ?? DefaultTwoTensors;
        int melRows = melRowsOverride ?? hp.NMels;

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16_384);
        Span<byte> buf4 = stackalloc byte[4];

        // Magic + 11 int32 hparams.
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, GgmlMagicLittleEndian);
        stream.Write(buf4);
        WriteInt32(stream, hp.NVocab);
        WriteInt32(stream, hp.NAudioCtx);
        WriteInt32(stream, hp.NAudioState);
        WriteInt32(stream, hp.NAudioHead);
        WriteInt32(stream, hp.NAudioLayer);
        WriteInt32(stream, hp.NTextCtx);
        WriteInt32(stream, hp.NTextState);
        WriteInt32(stream, hp.NTextHead);
        WriteInt32(stream, hp.NTextLayer);
        WriteInt32(stream, hp.NMels);
        WriteInt32(stream, hp.FType);

        // Mel filter bank.
        WriteInt32(stream, melRows);
        WriteInt32(stream, melFft);
        long melBytes = (long)Math.Max(0, melRows) * Math.Max(0, melFft) * sizeof(float);
        WriteZeroes(stream, melBytes);

        // Vocab table (minimal 1-byte entries).
        WriteInt32(stream, vocabCount);
        byte[] vocabEntry = [1, 0, 0, 0, (byte)'a'];
        for (int i = 0; i < vocabCount; i++)
        {
            stream.Write(vocabEntry);
        }

        // Tensors.
        for (int i = 0; i < tensorList.Count; i++)
        {
            TensorSpec t = tensorList[i];
            byte[] nameBytes = Encoding.UTF8.GetBytes(t.Name);
            WriteInt32(stream, t.OverrideNDims ?? t.Dimensions.Length);
            WriteInt32(stream, t.OverrideNameLen ?? nameBytes.Length);
            WriteInt32(stream, t.TensorType);

            for (int d = 0; d < t.Dimensions.Length; d++)
            {
                WriteInt32(stream, t.Dimensions[d]);
            }

            stream.Write(nameBytes);

            long payloadBytes = t.OverridePayloadBytes ?? ComputePayloadBytes(t.TensorType, t.Dimensions);
            WriteZeroes(stream, payloadBytes);
        }

        if (trailingGarbageBytes > 0)
        {
            WriteZeroes(stream, trailingGarbageBytes);
        }
    }

    private static long ComputePayloadBytes(int tensorType, int[] dims)
    {
        (int blockSize, int typeSize) = tensorType switch
        {
            0 => (1, 4),    // F32
            1 => (1, 2),    // F16
            2 => (32, 18),  // Q4_0
            3 => (32, 20),  // Q4_1
            6 => (32, 22),  // Q5_0
            7 => (32, 24),  // Q5_1
            8 => (32, 34),  // Q8_0
            9 => (32, 36),  // Q8_1
            10 => (256, 84),  // Q2_K
            11 => (256, 110), // Q3_K
            12 => (256, 144), // Q4_K
            13 => (256, 176), // Q5_K
            14 => (256, 210), // Q6_K
            15 => (256, 292), // Q8_K
            30 => (1, 2),     // BF16
            _ => (1, 4),
        };

        long elements = 1;
        for (int i = 0; i < dims.Length; i++)
        {
            elements *= Math.Max(1, dims[i]);
        }

        long blocks = Math.Max(1, elements / blockSize);
        return blocks * typeSize;
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteZeroes(Stream stream, long byteCount)
    {
        if (byteCount <= 0)
        {
            return;
        }

        byte[] chunk = new byte[Math.Min(byteCount, 8_192)];
        long remaining = byteCount;
        while (remaining > 0)
        {
            int write = (int)Math.Min(remaining, chunk.Length);
            stream.Write(chunk, 0, write);
            remaining -= write;
        }
    }
}
