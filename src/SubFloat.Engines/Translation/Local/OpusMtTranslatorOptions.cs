using System.Globalization;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Local;

/// <summary>
/// Settings for <see cref="OpusMtTranslator"/>. Defaults are the light CPU profile measured in the LC-50 spike:
/// int8, 2 intra threads, 1 inter thread, greedy decoding, no-repeat 3-grams and a 1.2 repetition penalty.
/// </summary>
public sealed class OpusMtTranslatorOptions
{
    public const int InterThreads = 1;
    public const int DefaultIntraThreads = 2;
    public const int MaxIntraThreads = 16;
    public const int DefaultBeamSize = 1;
    public const int DefaultNoRepeatNgramSize = 3;
    public const float DefaultRepetitionPenalty = 1.2f;
    public const int DefaultMaxSourceChars = 2_000;

    /// <summary>Greedy packing leaves every adjacent segment pair over the segment limit, so this many characters always fit in <see cref="MaxSegments"/>.</summary>
    public const int MaxSourceCharsLimit = (MaxSegments - 1) * DefaultMaxSegmentChars / 2;
    public const int DefaultMaxSegmentChars = 400;
    public const int MaxSegments = 32;
    public const int MaxBatchSize = 8;
    public const int MaxInputTokens = 256;
    public const int MaxDecodingLength = 256;

    public OpusMtTranslatorOptions(
        string packRootDirectory,
        string? nativeLibraryPath = null,
        int intraThreads = DefaultIntraThreads,
        int beamSize = DefaultBeamSize,
        int noRepeatNgramSize = DefaultNoRepeatNgramSize,
        float repetitionPenalty = DefaultRepetitionPenalty,
        int maxSourceChars = DefaultMaxSourceChars,
        OutputSanitizer? outputSanitizer = null,
        Action<OpusMtLogEntry>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packRootDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(intraThreads, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(intraThreads, MaxIntraThreads);
        ArgumentOutOfRangeException.ThrowIfLessThan(beamSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(beamSize, 8);
        ArgumentOutOfRangeException.ThrowIfLessThan(noRepeatNgramSize, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(noRepeatNgramSize, 16);
        if (!float.IsFinite(repetitionPenalty) || repetitionPenalty < 1f || repetitionPenalty > 4f)
        {
            throw new ArgumentOutOfRangeException(nameof(repetitionPenalty), repetitionPenalty, "Must be finite and between 1 and 4.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxSourceChars, 16);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxSourceChars, MaxSourceCharsLimit);

        PackRootDirectory = packRootDirectory;
        NativeLibraryPath = nativeLibraryPath;
        IntraThreads = intraThreads;
        BeamSize = beamSize;
        NoRepeatNgramSize = noRepeatNgramSize;
        RepetitionPenalty = repetitionPenalty;
        MaxSourceChars = maxSourceChars;
        OutputSanitizer = outputSanitizer ?? OutputSanitizer.Default;
        Log = log;
    }

    /// <summary>Directory holding one sub-directory per pack, named by catalog id (for example <c>opus-mt-en-vi</c>).</summary>
    public string PackRootDirectory { get; }

    public string? NativeLibraryPath { get; }

    public int IntraThreads { get; }

    /// <summary>
    /// Beam width (1 = greedy, the default). Only greedy decoding is cancellable per token inside CTranslate2; with a
    /// larger beam a cancelled call still runs to the end of the current batch before it returns.
    /// </summary>
    public int BeamSize { get; }

    public int NoRepeatNgramSize { get; }

    public float RepetitionPenalty { get; }

    /// <summary>Longest accepted source text after normalisation; longer input fails validation.</summary>
    public int MaxSourceChars { get; }

    public OutputSanitizer OutputSanitizer { get; }

    public Action<OpusMtLogEntry>? Log { get; }

    /// <summary>Average time per call above which partial captions are no longer translated.</summary>
    public static TimeSpan PartialLatencyBudget { get; } = TimeSpan.FromMilliseconds(500);

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"OpusMtTranslatorOptions(IntraThreads={IntraThreads}, InterThreads={InterThreads}, BeamSize={BeamSize}, NoRepeatNgramSize={NoRepeatNgramSize}, RepetitionPenalty={RepetitionPenalty}, MaxSourceChars={MaxSourceChars})");
}
