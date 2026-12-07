using System.Buffers.Binary;

namespace SubFloat.Engines.Transcription;

/// <summary>
/// Structural pre-validator for Whisper GGML binary model files.
/// Bounds and cross-checks all Whisper hyperparameters, mel filter dimensions, vocabulary entries,
/// and every tensor header/payload through to exact EOF using fixed stack buffers and checked
/// <see cref="long"/> arithmetic, preventing corrupted or crafted files from crashing or OOM-killing
/// native <c>whisper_init</c>.
/// </summary>
internal static class WhisperGgmlValidator
{
    // Standard ggml Whisper file magic: "lmgg" (0x67676d6c little-endian) + 11 int32 hparams = 48 bytes.
    private const uint GgmlMagicLittleEndian = 0x67676d6c;
    private const int HeaderBytes = 48;

    // Bounds covering all real Whisper model families (tiny.en/base.en = 51864, multilingual = 51865,
    // large-v3/turbo = 51866; fixed 1500 audio / 448 text context) while blocking native crashes/OOM.
    private const int MinVocabSize = 51_864;
    private const int MaxVocabSize = 51_866;
    private const int MinVocabTableCount = 50_000;
    private const int MaxSpecialVocabDelta = 2_000;
    private const int ExpectedAudioCtx = 1_500;
    private const int ExpectedTextCtx = 448;
    private const int MaxModelState = 1_280;
    private const int MaxHeads = 20;
    private const int MaxLayers = 32;
    private const int ExpectedMelFft = 201;
    private const int MaxQuantVersion = 2;
    private const int QuantVersionFactor = 1_000;
    private const int MaxTokenBytes = 4_096;

    // Tensor metadata bounds (real Whisper large-v3 has ~950 tensors, max name 40 bytes, max dim 51,866).
    private const int MaxTensorCount = 2_000;
    private const int MaxTensorDims = 4;
    private const int MaxTensorNameLength = 64;
    private const int MaxTensorDimension = 1 << 20;
    private const long MaxTensorElements = 256L * 1024 * 1024;

    /// <summary>Whisper's multilingual vocabulary has 51,865 or more tokens; English-only (<c>.en</c>) models have 51,864.</summary>
    public const int MultilingualVocabSize = 51_865;

    /// <summary>Validates the file and returns its header <c>n_vocab</c>.</summary>
    public static int ValidateFile(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelNotFound,
                "Whisper model file was not found.",
                fullPath);
        }

        try
        {
            using var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 8192);
            return ValidateStream(fileStream, fullPath);
        }
        catch (WhisperTranscriptionException)
        {
            throw;
        }
        catch (FileNotFoundException ex)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelNotFound,
                "Whisper model file was not found.",
                fullPath,
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.ModelLoadFailed,
                "Whisper model file could not be read or is truncated.",
                fullPath,
                ex);
        }
    }

    private static int ValidateStream(FileStream stream, string fullPath)
    {
        long fileLength = stream.Length;
        if (fileLength < HeaderBytes)
        {
            throw LoadFailed(
                fullPath,
                $"Whisper model file is truncated ({fileLength} bytes; expected at least {HeaderBytes} bytes).");
        }

        Span<byte> header = stackalloc byte[HeaderBytes];
        stream.ReadExactly(header);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        if (magic != GgmlMagicLittleEndian)
        {
            throw LoadFailed(fullPath, "Whisper model file does not have a valid GGML header.");
        }

        int nVocab = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
        int nAudioCtx = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4));
        int nAudioState = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(12, 4));
        int nAudioHead = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(16, 4));
        int nAudioLayer = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(20, 4));
        int nTextCtx = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(24, 4));
        int nTextState = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(28, 4));
        int nTextHead = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(32, 4));
        int nTextLayer = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(36, 4));
        int nMels = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(40, 4));
        int ftype = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(44, 4));

        ValidateHyperparameters(
            fullPath,
            nVocab,
            nAudioCtx,
            nAudioState,
            nAudioHead,
            nAudioLayer,
            nTextCtx,
            nTextState,
            nTextHead,
            nTextLayer,
            nMels,
            ftype);

        ValidateMelFilterBank(stream, fullPath, fileLength, nMels);
        ValidateVocabularyTable(stream, fullPath, fileLength, nVocab);
        ValidateAllTensors(stream, fullPath, fileLength);
        return nVocab;
    }

    private static void ValidateHyperparameters(
        string fullPath,
        int nVocab,
        int nAudioCtx,
        int nAudioState,
        int nAudioHead,
        int nAudioLayer,
        int nTextCtx,
        int nTextState,
        int nTextHead,
        int nTextLayer,
        int nMels,
        int ftype)
    {
        if (nVocab < MinVocabSize || nVocab > MaxVocabSize)
        {
            throw LoadFailed(fullPath, $"Whisper model vocabulary size ({nVocab}) is outside supported bounds.");
        }

        if (nAudioCtx != ExpectedAudioCtx)
        {
            throw LoadFailed(fullPath, $"Whisper model audio context ({nAudioCtx}) is not supported (expected {ExpectedAudioCtx}).");
        }

        if (nAudioState < 1 || nAudioState > MaxModelState || nAudioHead < 1 || nAudioHead > MaxHeads || (nAudioState % nAudioHead) != 0)
        {
            throw LoadFailed(fullPath, "Whisper model audio state/head dimensions are invalid.");
        }

        if (nAudioLayer < 1 || nAudioLayer > MaxLayers)
        {
            throw LoadFailed(fullPath, $"Whisper model audio layer count ({nAudioLayer}) is outside supported bounds.");
        }

        if (nTextCtx != ExpectedTextCtx)
        {
            throw LoadFailed(fullPath, $"Whisper model text context ({nTextCtx}) is not supported (expected {ExpectedTextCtx}).");
        }

        if (nTextState < 1 || nTextState > MaxModelState || nTextHead < 1 || nTextHead > MaxHeads || (nTextState % nTextHead) != 0)
        {
            throw LoadFailed(fullPath, "Whisper model text state/head dimensions are invalid.");
        }

        if (nTextLayer < 1 || nTextLayer > MaxLayers)
        {
            throw LoadFailed(fullPath, $"Whisper model text layer count ({nTextLayer}) is outside supported bounds.");
        }

        if (nMels is not 80 and not 128)
        {
            throw LoadFailed(fullPath, $"Whisper model mel bin count ({nMels}) is not supported (expected 80 or 128).");
        }

        if (ftype < 0)
        {
            throw LoadFailed(fullPath, "Whisper model file header contains a negative ftype.");
        }

        int quantVersion = ftype / QuantVersionFactor;
        int rawFtype = ftype % QuantVersionFactor;
        if (quantVersion > MaxQuantVersion || !IsSupportedFileType(rawFtype))
        {
            throw LoadFailed(fullPath, $"Whisper model file ftype ({ftype}) is not a supported GGML quantization type.");
        }
    }

    private static void ValidateMelFilterBank(FileStream stream, string fullPath, long fileLength, int expectedMels)
    {
        Span<byte> pair = stackalloc byte[8];
        if (!TryReadExactly(stream, pair))
        {
            throw LoadFailed(fullPath, "Whisper model file is truncated (file ended inside mel filter header).");
        }

        int nMel = BinaryPrimitives.ReadInt32LittleEndian(pair[..4]);
        int nFft = BinaryPrimitives.ReadInt32LittleEndian(pair[4..8]);
        if (nMel != expectedMels || nFft != ExpectedMelFft)
        {
            throw LoadFailed(
                fullPath,
                $"Whisper model mel filter dimensions ({nMel}x{nFft}) do not match expected {expectedMels}x{ExpectedMelFft}.");
        }

        long melFilterBytes = checked((long)nMel * nFft * sizeof(float));
        if (melFilterBytes > fileLength - stream.Position)
        {
            throw LoadFailed(fullPath, "Whisper model file is truncated (file ended inside mel filter table).");
        }

        stream.Seek(melFilterBytes, SeekOrigin.Current);
    }

    private static void ValidateVocabularyTable(FileStream stream, string fullPath, long fileLength, int headerVocabSize)
    {
        Span<byte> intBuf = stackalloc byte[4];
        if (!TryReadExactly(stream, intBuf))
        {
            throw LoadFailed(fullPath, "Whisper model file is truncated (file ended before vocabulary table).");
        }

        int vocabCount = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
        if (vocabCount < MinVocabTableCount
            || vocabCount > headerVocabSize
            || (headerVocabSize - vocabCount) > MaxSpecialVocabDelta)
        {
            throw LoadFailed(
                fullPath,
                $"Whisper model vocabulary table count ({vocabCount}) does not match header n_vocab ({headerVocabSize}).");
        }

        for (int i = 0; i < vocabCount; i++)
        {
            if (!TryReadExactly(stream, intBuf))
            {
                throw LoadFailed(fullPath, "Whisper model file is truncated (file ended inside vocabulary table).");
            }

            int tokenLen = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
            if (tokenLen < 0 || tokenLen > MaxTokenBytes || tokenLen > fileLength - stream.Position)
            {
                throw LoadFailed(fullPath, "Whisper model file is truncated (file ended inside vocabulary entry).");
            }

            if (tokenLen > 0)
            {
                stream.Seek(tokenLen, SeekOrigin.Current);
            }
        }
    }

    private static void ValidateAllTensors(FileStream stream, string fullPath, long fileLength)
    {
        Span<byte> tensorHeader = stackalloc byte[12];
        Span<byte> dimsBuf = stackalloc byte[MaxTensorDims * sizeof(int)];
        int tensorCount = 0;

        while (stream.Position < fileLength)
        {
            tensorCount++;
            if (tensorCount > MaxTensorCount)
            {
                throw LoadFailed(fullPath, $"Whisper model file exceeds maximum supported tensor count ({MaxTensorCount}).");
            }

            if (!TryReadExactly(stream, tensorHeader))
            {
                throw LoadFailed(fullPath, $"Whisper model file is truncated or has trailing garbage at tensor {tensorCount}.");
            }

            int nDims = BinaryPrimitives.ReadInt32LittleEndian(tensorHeader[..4]);
            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(tensorHeader[4..8]);
            int tensorType = BinaryPrimitives.ReadInt32LittleEndian(tensorHeader[8..12]);

            if (nDims < 1 || nDims > MaxTensorDims)
            {
                throw LoadFailed(fullPath, $"Whisper model tensor {tensorCount} has invalid dimension count ({nDims}).");
            }

            if (nameLen < 1 || nameLen > MaxTensorNameLength)
            {
                throw LoadFailed(fullPath, $"Whisper model tensor {tensorCount} has invalid name length ({nameLen}).");
            }

            if (!TryGetTensorTypeLayout(tensorType, out int blockSize, out int typeSize))
            {
                throw LoadFailed(fullPath, $"Whisper model tensor {tensorCount} uses unsupported GGML tensor type ({tensorType}).");
            }

            int dimBytes = nDims * sizeof(int);
            if (!TryReadExactly(stream, dimsBuf[..dimBytes]))
            {
                throw LoadFailed(fullPath, $"Whisper model file is truncated inside dimensions of tensor {tensorCount}.");
            }

            long ne0 = BinaryPrimitives.ReadInt32LittleEndian(dimsBuf[..4]);
            if (ne0 < 1 || ne0 > MaxTensorDimension || (ne0 % blockSize) != 0)
            {
                throw LoadFailed(fullPath, $"Whisper model tensor {tensorCount} has invalid or unaligned inner dimension ({ne0}).");
            }

            long elements = ne0;
            long outerElements = 1;
            for (int d = 1; d < nDims; d++)
            {
                long dim = BinaryPrimitives.ReadInt32LittleEndian(dimsBuf.Slice(d * sizeof(int), sizeof(int)));
                if (dim < 1 || dim > MaxTensorDimension)
                {
                    throw LoadFailed(fullPath, $"Whisper model tensor {tensorCount} has invalid dimension ({dim}).");
                }

                try
                {
                    outerElements = checked(outerElements * dim);
                    elements = checked(elements * dim);
                }
                catch (OverflowException)
                {
                    throw LoadFailed(fullPath, $"Whisper model tensor {tensorCount} dimensions overflow supported element bounds.");
                }

                if (elements > MaxTensorElements)
                {
                    throw LoadFailed(fullPath, $"Whisper model tensor {tensorCount} exceeds supported element count.");
                }
            }

            long payloadBytes;
            try
            {
                long rowBytes = checked((ne0 / blockSize) * typeSize);
                payloadBytes = checked(rowBytes * outerElements);
            }
            catch (OverflowException)
            {
                throw LoadFailed(fullPath, $"Whisper model tensor {tensorCount} byte size overflows supported bounds.");
            }

            if (nameLen > fileLength - stream.Position)
            {
                throw LoadFailed(fullPath, $"Whisper model file is truncated inside name of tensor {tensorCount}.");
            }

            stream.Seek(nameLen, SeekOrigin.Current);

            if (payloadBytes > fileLength - stream.Position)
            {
                throw LoadFailed(fullPath, $"Whisper model file is truncated inside payload of tensor {tensorCount}.");
            }

            stream.Seek(payloadBytes, SeekOrigin.Current);
        }

        if (tensorCount == 0)
        {
            throw LoadFailed(fullPath, "Whisper model file is truncated (file contains no tensor weights).");
        }

        if (stream.Position != fileLength)
        {
            throw LoadFailed(fullPath, "Whisper model file contains unexpected trailing bytes.");
        }
    }

    // Note: raw ftype 4 (GGML_FTYPE_MOSTLY_Q4_1_SOME_F16) is intentionally excluded because native ggml
    // maps it to GGML_TYPE_COUNT and aborts via GGML_ASSERT during whisper_init.
    private static bool IsSupportedFileType(int rawFtype) => rawFtype is
        0 or  // GGML_FTYPE_ALL_F32
        1 or  // GGML_FTYPE_MOSTLY_F16
        2 or  // GGML_FTYPE_MOSTLY_Q4_0
        3 or  // GGML_FTYPE_MOSTLY_Q4_1
        7 or  // GGML_FTYPE_MOSTLY_Q8_0
        8 or  // GGML_FTYPE_MOSTLY_Q5_0
        9 or  // GGML_FTYPE_MOSTLY_Q5_1
        10 or // GGML_FTYPE_MOSTLY_Q2_K
        11 or // GGML_FTYPE_MOSTLY_Q3_K
        12 or // GGML_FTYPE_MOSTLY_Q4_K
        13 or // GGML_FTYPE_MOSTLY_Q5_K
        14;   // GGML_FTYPE_MOSTLY_Q6_K

    private static bool TryGetTensorTypeLayout(int tensorType, out int blockSize, out int typeSize)
    {
        (blockSize, typeSize) = tensorType switch
        {
            0 => (1, 4),      // F32
            1 => (1, 2),      // F16
            2 => (32, 18),    // Q4_0
            3 => (32, 20),    // Q4_1
            6 => (32, 22),    // Q5_0
            7 => (32, 24),    // Q5_1
            8 => (32, 34),    // Q8_0
            9 => (32, 36),    // Q8_1
            10 => (256, 84),  // Q2_K
            11 => (256, 110), // Q3_K
            12 => (256, 144), // Q4_K
            13 => (256, 176), // Q5_K
            14 => (256, 210), // Q6_K
            15 => (256, 292), // Q8_K
            30 => (1, 2),     // BF16
            _ => (0, 0),
        };

        return blockSize > 0;
    }

    private static bool TryReadExactly(Stream stream, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = stream.Read(destination[totalRead..]);
            if (read == 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }

    private static WhisperTranscriptionException LoadFailed(string fullPath, string message)
        => new(WhisperTranscriptionErrorKind.ModelLoadFailed, message, fullPath);
}
