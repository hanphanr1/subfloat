using System.Globalization;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Local;

/// <summary>
/// Settings for <see cref="OpusMtTranslator"/>. Defaults are the light CPU profile measured in the LC-50 spike:
/// int8, 2 intra threads, 1 inter thread, greedy decoding, no-repeat 3-grams and a 1.2 repetition penalty.
/// Two intra threads is also the cap the app runs with, so translation plus 2-thread ASR fits a 4-core CPU.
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
        Action<OpusMtLogEntry>? log = null,
        bool preferEnhancedPacks = true)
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
        PreferEnhancedPacks = preferEnhancedPacks;
    }

    /// <summary>Directory holding one sub-directory per pack, named by catalog id (for example <c>opus-mt-en-vi</c>).</summary>
    public string PackRootDirectory { get; }

    public string? NativeLibraryPath { get; }

    public int IntraThreads { get; }

    /// <summary>
    /// Beam width (<c>1</c> = greedy, the shipped product default for all normal and retry local paths).
    /// Explicit overrides in <c>1..8</c> are accepted solely for offline quality/speed comparison benchmarks;
    /// only greedy decoding is cancellable per token inside CTranslate2.
    /// </summary>
    public int BeamSize { get; }

    public int NoRepeatNgramSize { get; }

    public float RepetitionPenalty { get; }

    /// <summary>Longest accepted source text after normalisation; longer input fails validation.</summary>
    public int MaxSourceChars { get; }

    public OutputSanitizer OutputSanitizer { get; }

    public Action<OpusMtLogEntry>? Log { get; }

    /// <summary>
    /// When <see langword="true"/> (the default), a leg uses an installed enhanced pack
    /// (<see cref="OpusMtRoute.GetLegCandidates"/>) before the route's own pack. <see langword="false"/> keeps every
    /// leg on the light packs, for machines that cannot afford the larger model.
    /// </summary>
    public bool PreferEnhancedPacks { get; }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"OpusMtTranslatorOptions(IntraThreads={IntraThreads}, InterThreads={InterThreads}, BeamSize={BeamSize}, NoRepeatNgramSize={NoRepeatNgramSize}, RepetitionPenalty={RepetitionPenalty}, MaxSourceChars={MaxSourceChars}, PreferEnhancedPacks={PreferEnhancedPacks})");
}
