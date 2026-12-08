using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SubFloat.Engines.Transcription;

/// <summary>Typed error raised when a SentencePiece <c>bpe.model</c> protobuf cannot be converted to <c>bpe.vocab</c>.</summary>
public sealed class SentencePieceVocabException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// BCL-only protobuf wire reader that converts a SentencePiece <c>bpe.model</c> (<c>ModelProto.pieces{piece=1,score=2}</c>)
/// into the tab-delimited <c>bpe.vocab</c> format expected by sherpa-onnx modified beam search with hotwords.
/// </summary>
/// <remarks>
/// Resource bounds: rejects inputs exceeding <see cref="MaxModelBytes"/> (16 MiB) or containing more than
/// <see cref="MaxPieces"/> (100 000) pieces. Writes <c>bpe.vocab</c> atomically beside <c>bpe.model</c> once and
/// reuses it on subsequent runs.
/// </remarks>
public static class SentencePieceVocab
{
    /// <summary>Hard upper bound on vocabulary pieces accepted from a <c>bpe.model</c> file.</summary>
    public const int MaxPieces = 100_000;

    /// <summary>Hard upper bound on input <c>bpe.model</c> byte length (16 MiB).</summary>
    public const int MaxModelBytes = 16 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Ensures a non-empty <c>bpe.vocab</c> file exists beside <paramref name="bpeModelPath"/>, converting
    /// <paramref name="bpeModelPath"/> once via atomic temp-file write and rename.
    /// </summary>
    public static string EnsureVocabFile(string bpeModelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bpeModelPath);
        string fullModelPath = Path.GetFullPath(bpeModelPath);
        if (!File.Exists(fullModelPath))
        {
            throw new SentencePieceVocabException("SentencePiece bpe.model file does not exist.");
        }

        string directory = Path.GetDirectoryName(fullModelPath)
            ?? throw new SentencePieceVocabException("SentencePiece bpe.model path has no parent directory.");
        string vocabPath = Path.Combine(directory, "bpe.vocab");
        if (File.Exists(vocabPath) && new FileInfo(vocabPath).Length > 0)
        {
            return vocabPath;
        }

        var fileInfo = new FileInfo(fullModelPath);
        if (fileInfo.Length <= 0 || fileInfo.Length > MaxModelBytes)
        {
            throw new SentencePieceVocabException($"SentencePiece bpe.model size ({fileInfo.Length} bytes) is outside valid bounds.");
        }

        byte[] modelBytes = File.ReadAllBytes(fullModelPath);
        string vocabText = Convert(modelBytes);

        string tempPath = Path.Combine(directory, $".bpe.vocab.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] utf8 = StrictUtf8.GetBytes(vocabText);
                stream.Write(utf8, 0, utf8.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, vocabPath, overwrite: true);
            return vocabPath;
        }
        catch (Exception ex) when (ex is not SentencePieceVocabException)
        {
            TryDelete(tempPath);
            throw new SentencePieceVocabException("Failed to write converted bpe.vocab file.", ex);
        }
    }

    /// <summary>Converts raw <c>ModelProto</c> protobuf bytes into tab-delimited <c>piece\tscore\n</c> lines.</summary>
    public static string Convert(ReadOnlySpan<byte> modelBytes)
    {
        if (modelBytes.IsEmpty || modelBytes.Length > MaxModelBytes)
        {
            throw new SentencePieceVocabException($"SentencePiece model length ({modelBytes.Length} bytes) is outside valid bounds.");
        }

        var sb = new StringBuilder(Math.Min(modelBytes.Length, 32 * 1024));
        int offset = 0;
        int pieceCount = 0;

        while (offset < modelBytes.Length)
        {
            ulong tag = ReadVarint(modelBytes, ref offset);
            ulong fieldNumber = tag >> 3;
            int wireType = (int)(tag & 0x7);

            if (fieldNumber == 0)
            {
                throw new SentencePieceVocabException("Encountered invalid protobuf field number 0 in ModelProto.");
            }

            if (fieldNumber == 1 && wireType == 2)
            {
                pieceCount++;
                if (pieceCount > MaxPieces)
                {
                    throw new SentencePieceVocabException($"SentencePiece model exceeds the {MaxPieces} piece limit.");
                }

                int subLength = ReadLength(modelBytes, ref offset);
                ReadOnlySpan<byte> pieceBytes = modelBytes.Slice(offset, subLength);
                offset += subLength;

                (string piece, float score) = ReadSentencePiece(pieceBytes);
                sb.Append(piece);
                sb.Append('\t');
                sb.Append(FormatScore(score));
                sb.Append('\n');
            }
            else
            {
                SkipField(modelBytes, ref offset, wireType);
            }
        }

        if (pieceCount == 0)
        {
            throw new SentencePieceVocabException("SentencePiece model contains no vocabulary pieces.");
        }

        return sb.ToString();
    }

    private static (string Piece, float Score) ReadSentencePiece(ReadOnlySpan<byte> buffer)
    {
        string? piece = null;
        float score = 0f;
        int offset = 0;

        while (offset < buffer.Length)
        {
            ulong tag = ReadVarint(buffer, ref offset);
            ulong fieldNumber = tag >> 3;
            int wireType = (int)(tag & 0x7);

            if (fieldNumber == 0)
            {
                throw new SentencePieceVocabException("Encountered invalid protobuf field number 0 in SentencePiece.");
            }

            if (fieldNumber == 1 && wireType == 2)
            {
                int len = ReadLength(buffer, ref offset);
                try
                {
                    piece = StrictUtf8.GetString(buffer.Slice(offset, len));
                }
                catch (DecoderFallbackException ex)
                {
                    throw new SentencePieceVocabException("Invalid UTF-8 sequence in SentencePiece piece string.", ex);
                }

                offset += len;
            }
            else if (fieldNumber == 2 && wireType == 5)
            {
                if (offset + 4 > buffer.Length)
                {
                    throw new SentencePieceVocabException("Truncated float32 score in SentencePiece.");
                }

                score = BinaryPrimitives.ReadSingleLittleEndian(buffer.Slice(offset, 4));
                offset += 4;
            }
            else
            {
                SkipField(buffer, ref offset, wireType);
            }
        }

        if (piece is null)
        {
            throw new SentencePieceVocabException("SentencePiece entry is missing required piece text.");
        }

        return (piece, score);
    }

    private static string FormatScore(float score)
    {
        if (!float.IsFinite(score))
        {
            throw new SentencePieceVocabException("Non-finite score encountered in SentencePiece model.");
        }

        double widened = score;
        if (widened == Math.Truncate(widened) && Math.Abs(widened) < 1e16)
        {
            return widened.ToString("0.0", CultureInfo.InvariantCulture);
        }

        return widened.ToString("G", CultureInfo.InvariantCulture);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> buffer, ref int offset)
    {
        ulong result = 0;
        int shift = 0;

        while (true)
        {
            if (offset >= buffer.Length)
            {
                throw new SentencePieceVocabException("Unexpected end of protobuf stream while reading varint.");
            }

            if (shift >= 64)
            {
                throw new SentencePieceVocabException("Malformed varint exceeds 64 bits.");
            }

            byte b = buffer[offset++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    private static int ReadLength(ReadOnlySpan<byte> buffer, ref int offset)
    {
        ulong raw = ReadVarint(buffer, ref offset);
        if (raw > (ulong)(buffer.Length - offset))
        {
            throw new SentencePieceVocabException("Truncated length-delimited protobuf field.");
        }

        return (int)raw;
    }

    private static void SkipField(ReadOnlySpan<byte> buffer, ref int offset, int wireType)
    {
        switch (wireType)
        {
            case 0:
                _ = ReadVarint(buffer, ref offset);
                break;
            case 1:
                if (offset + 8 > buffer.Length)
                {
                    throw new SentencePieceVocabException("Truncated 64-bit protobuf field.");
                }

                offset += 8;
                break;
            case 2:
                int len = ReadLength(buffer, ref offset);
                offset += len;
                break;
            case 5:
                if (offset + 4 > buffer.Length)
                {
                    throw new SentencePieceVocabException("Truncated 32-bit protobuf field.");
                }

                offset += 4;
                break;
            default:
                throw new SentencePieceVocabException($"Unsupported protobuf wire type {wireType}.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
