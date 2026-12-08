using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SubFloat.Engines.Tests.EndToEnd;
using SubFloat.Engines.Transcription;
using Xunit;

namespace SubFloat.Engines.Tests.Transcription;

public sealed class SentencePieceVocabTests
{
    [Fact]
    public void Converts_synthetic_sentencepiece_protobuf_and_writes_once_atomically()
    {
        byte[] proto = BuildModelProto(
        [
            ("<blk>", 0.0f),
            ("<unk>", 0.0f),
            ("\u2581THE", -3.25f),
            ("\u2581DOCKER", -7.5f),
        ]);

        string vocab = SentencePieceVocab.Convert(proto);
        Assert.Equal("<blk>\t0.0\n<unk>\t0.0\n\u2581THE\t-3.25\n\u2581DOCKER\t-7.5\n", vocab);

        using var dir = new TempDirectory("subfloat-spm-");
        string modelPath = dir.Combine("bpe.model");
        File.WriteAllBytes(modelPath, proto);

        string vocabPath = SentencePieceVocab.EnsureVocabFile(modelPath);
        Assert.Equal(dir.Combine("bpe.vocab"), vocabPath);
        Assert.Equal(vocab, File.ReadAllText(vocabPath, Encoding.UTF8));

        // Second call reuses existing bpe.vocab without rewriting.
        DateTime firstWrite = File.GetLastWriteTimeUtc(vocabPath);
        string secondPath = SentencePieceVocab.EnsureVocabFile(modelPath);
        Assert.Equal(vocabPath, secondPath);
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(vocabPath));
    }

    [Fact]
    public void Rejects_truncated_garbage_empty_and_over_limit_protobufs_with_typed_error()
    {
        Assert.Throws<SentencePieceVocabException>(() => SentencePieceVocab.Convert([]));
        Assert.Throws<SentencePieceVocabException>(() => SentencePieceVocab.Convert([0xFF, 0xFF, 0xFF]));
        Assert.Throws<SentencePieceVocabException>(() => SentencePieceVocab.Convert([0x0A, 0x10, 0x01, 0x02])); // truncated length
        Assert.Throws<SentencePieceVocabException>(() => SentencePieceVocab.Convert([0x08, 0x01])); // valid varint field 1, but 0 pieces

        // > 100,000 pieces must fail cleanly without crashing.
        using var huge = new MemoryStream();
        byte[] onePiece = BuildSentencePieceMessage("A", -1.0f);
        for (int i = 0; i <= SentencePieceVocab.MaxPieces; i++)
        {
            huge.WriteByte(0x0A); // field 1, wire type 2
            WriteVarint(huge, (ulong)onePiece.Length);
            huge.Write(onePiece);
        }

        Assert.Throws<SentencePieceVocabException>(() => SentencePieceVocab.Convert(huge.ToArray()));
    }

    [Fact]
    public void Converts_real_bpe_model_to_pinned_sha256_when_installed()
    {
        string? modelDir = Environment.GetEnvironmentVariable("SUBFLOAT_MODEL_DIR");
        if (string.IsNullOrWhiteSpace(modelDir))
        {
            return;
        }

        string[] candidates =
        [
            Path.Combine(modelDir, "sherpa-zipformer-en-giga-int8", "bpe.model"),
            Path.Combine(modelDir, "sherpa-zipformer-en-int8", "bpe.model"),
        ];
        string? bpeModel = candidates.FirstOrDefault(File.Exists);
        if (bpeModel is null)
        {
            return;
        }

        string vocab = SentencePieceVocab.Convert(File.ReadAllBytes(bpeModel));
        string sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(vocab)));
        Assert.Equal("f191a4935f668fa8cd8e607bcd378404f948321cd3134a5ea13d324ba921673d", sha);
    }

    private static byte[] BuildModelProto((string Piece, float Score)[] pieces)
    {
        using var ms = new MemoryStream();
        foreach ((string piece, float score) in pieces)
        {
            byte[] sub = BuildSentencePieceMessage(piece, score);
            ms.WriteByte(0x0A); // field 1, wire type 2
            WriteVarint(ms, (ulong)sub.Length);
            ms.Write(sub);
        }

        return ms.ToArray();
    }

    private static byte[] BuildSentencePieceMessage(string piece, float score)
    {
        using var ms = new MemoryStream();
        byte[] utf8 = Encoding.UTF8.GetBytes(piece);
        ms.WriteByte(0x0A); // field 1 (piece), wire type 2
        WriteVarint(ms, (ulong)utf8.Length);
        ms.Write(utf8);

        ms.WriteByte(0x15); // field 2 (score), wire type 5 (fixed32)
        Span<byte> scoreBytes = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(scoreBytes, score);
        ms.Write(scoreBytes);
        return ms.ToArray();
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
    }
}
