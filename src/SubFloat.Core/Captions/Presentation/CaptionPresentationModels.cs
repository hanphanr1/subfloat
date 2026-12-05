using System.Collections.Immutable;
using SubFloat.Core.Settings;

namespace SubFloat.Core.Captions.Presentation;

/// <summary>Half-open character span within a <see cref="CaptionLine.Text"/> string.</summary>
public readonly record struct CaptionTextSpan(int Start, int Length)
{
    public static CaptionTextSpan Empty => default;

    public int End => Start + Length;

    public bool IsEmpty => Length == 0;
}

/// <summary>Immutable rendered caption line with committed and unstable tail spans.</summary>
public readonly record struct CaptionLine(
    long LineId,
    string Text,
    CaptionTextSpan CommittedSpan,
    CaptionTextSpan TailSpan,
    int CellWidth,
    long SegmentId,
    bool IsSourceFallback = false)
{
    public static CaptionLine Empty => new(0, string.Empty, CaptionTextSpan.Empty, CaptionTextSpan.Empty, 0, 0, false);

    public bool IsEmpty => Text.Length == 0;

    /// <summary>Committed (stable) prefix slice of <see cref="Text"/>.</summary>
    public ReadOnlySpan<char> CommittedText => Text.AsSpan(CommittedSpan.Start, CommittedSpan.Length);

    /// <summary>Unstable tail slice of <see cref="Text"/>.</summary>
    public ReadOnlySpan<char> TailText => Text.AsSpan(TailSpan.Start, TailSpan.Length);
}

/// <summary>Line-level transition emitted alongside a caption snapshot for overlay motion.</summary>
public enum CaptionTrackTransition
{
    None,
    Updated,
    LineAdded,
    LineScrolled,
    Expired,
    Cleared,
    ModeChanged,
}

/// <summary>Overlay lifecycle status input mapped to pill presentation per SPEC §5.3.</summary>
public enum CaptionOverlayStatus
{
    Hidden,
    LoadingModel,
    Listening,
    Silence,
    Paused,
    Slow,
    TranslationUnavailable,
    Error,
}

/// <summary>Pill badge kind rendered by the overlay view model without UI coupling.</summary>
public enum CaptionPillKind
{
    None,
    LoadingModel,
    Listening,
    Paused,
    TranslationUnavailable,
    Error,
}

/// <summary>Immutable status pill presentation state.</summary>
public readonly record struct CaptionPillState(
    CaptionPillKind Kind,
    bool IsVisible,
    string? ReasonCode = null)
{
    public static CaptionPillState Hidden => new(CaptionPillKind.None, false, null);
}

/// <summary>Translation state attached to a segment.</summary>
public enum CaptionTranslationState
{
    Ready,
    Pending,
    Unavailable,
    SkippedSameLanguage,
}

/// <summary>Disposition returned when applying a translation update to <see cref="CaptionPresenter"/>.</summary>
public enum CaptionTranslationDisposition
{
    Displayed,
    HistoryOnly,
    SkippedSameLanguage,
    IgnoredEmpty,
}

/// <summary>Presenter input corresponding to a streaming partial hypothesis update.</summary>
public readonly record struct CaptionPartialUpdate(
    long SegmentId,
    string CommittedText,
    string TailText,
    string? Language);

/// <summary>Presenter input corresponding to a finalized speech segment.</summary>
public readonly record struct CaptionFinalUpdate(
    long SegmentId,
    string Text,
    TimeSpan Start,
    TimeSpan End,
    string? Language);

/// <summary>Presenter input corresponding to a partial or final translation for a segment.</summary>
public readonly record struct CaptionTranslationUpdate(
    long SegmentId,
    string Text,
    bool IsFinal,
    CaptionTranslationState State = CaptionTranslationState.Ready);

/// <summary>Output of a single <see cref="CaptionLineLayouter"/> update.</summary>
public readonly record struct CaptionLayoutResult(
    ImmutableArray<CaptionLine> Lines,
    CaptionTrackTransition Transition,
    int ScrollDelta,
    long VisibleTopLineId,
    long TipLineId,
    bool TextChanged);

/// <summary>Immutable presentation snapshot consumed by the overlay view model.</summary>
public sealed record CaptionPresentationSnapshot(
    ImmutableArray<CaptionLine> SourceLines,
    ImmutableArray<CaptionLine> TranslationLines,
    CaptionMode Mode,
    CaptionPillState Pill,
    bool IsOverlayVisible,
    bool IsSameLanguageActive,
    CaptionTrackTransition SourceTransition,
    CaptionTrackTransition TranslationTransition,
    int SourceScrollDelta,
    int TranslationScrollDelta,
    long SequenceNumber,
    DateTimeOffset? ExpiresAtUtc)
{
    /// <summary>Total reserved line slots across source and translation tracks (constant per mode).</summary>
    public int TotalSlotCount => SourceLines.Length + TranslationLines.Length;

    /// <summary>Returns <see langword="true"/> if any reserved slot currently holds non-empty text.</summary>
    public bool HasVisibleText
    {
        get
        {
            for (int i = 0; i < SourceLines.Length; i++)
            {
                if (!SourceLines[i].IsEmpty)
                {
                    return true;
                }
            }

            for (int i = 0; i < TranslationLines.Length; i++)
            {
                if (!TranslationLines[i].IsEmpty)
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>Result of applying a source partial or final update to <see cref="CaptionPresenter"/>.</summary>
public readonly record struct CaptionSourceUpdateResult(
    CaptionPresentationSnapshot Snapshot,
    bool RequiresTranslation);

/// <summary>Result of applying a translation update to <see cref="CaptionPresenter"/>.</summary>
public readonly record struct CaptionTranslationResult(
    CaptionPresentationSnapshot Snapshot,
    CaptionTranslationDisposition Disposition);

/// <summary>Configuration and timing bounds for <see cref="CaptionPresenter"/>.</summary>
public sealed record CaptionPresenterOptions
{
    public const int DefaultCellsPerLine = 42;
    public const int DefaultMaxLinesPerLanguage = 2;
    public const int MinAllowedLinesPerLanguage = 1;
    public const int MaxAllowedLinesPerLanguage = 2;

    public static readonly TimeSpan DefaultMinDisplayDuration = TimeSpan.FromMilliseconds(1_200);
    public static readonly TimeSpan DefaultMinExpiryDuration = TimeSpan.FromMilliseconds(2_500);
    public static readonly TimeSpan DefaultMaxExpiryDuration = TimeSpan.FromMilliseconds(7_000);
    public static readonly TimeSpan DefaultPerCharExpiryDuration = TimeSpan.FromMilliseconds(60);
    public static readonly TimeSpan DefaultSilencePillDuration = TimeSpan.FromMilliseconds(3_000);

    public CaptionMode Mode { get; init; } = CaptionMode.Dual;

    public int CellsPerLine { get; init; } = DefaultCellsPerLine;

    public int MaxLinesPerLanguage { get; init; } = DefaultMaxLinesPerLanguage;

    public string TargetLanguage { get; init; } = "vi";

    public TimeSpan MinDisplayDuration { get; init; } = DefaultMinDisplayDuration;

    public TimeSpan MinExpiryDuration { get; init; } = DefaultMinExpiryDuration;

    public TimeSpan MaxExpiryDuration { get; init; } = DefaultMaxExpiryDuration;

    public TimeSpan PerCharExpiryDuration { get; init; } = DefaultPerCharExpiryDuration;

    public TimeSpan SilencePillDuration { get; init; } = DefaultSilencePillDuration;

    /// <summary>Validates option invariants and throws <see cref="ArgumentOutOfRangeException"/> on invalid values.</summary>
    public void Validate()
    {
        if (CellsPerLine <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(CellsPerLine), CellsPerLine, "CellsPerLine must be positive.");
        }

        if (MaxLinesPerLanguage is < MinAllowedLinesPerLanguage or > MaxAllowedLinesPerLanguage)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxLinesPerLanguage),
                MaxLinesPerLanguage,
                $"MaxLinesPerLanguage must be between {MinAllowedLinesPerLanguage} and {MaxAllowedLinesPerLanguage}.");
        }

        if (MinDisplayDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MinDisplayDuration), MinDisplayDuration, "MinDisplayDuration cannot be negative.");
        }

        if (MinExpiryDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MinExpiryDuration), MinExpiryDuration, "MinExpiryDuration cannot be negative.");
        }

        if (MaxExpiryDuration < MinExpiryDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxExpiryDuration), MaxExpiryDuration, "MaxExpiryDuration must be >= MinExpiryDuration.");
        }

        if (PerCharExpiryDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(PerCharExpiryDuration), PerCharExpiryDuration, "PerCharExpiryDuration cannot be negative.");
        }

        if (SilencePillDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(SilencePillDuration), SilencePillDuration, "SilencePillDuration cannot be negative.");
        }
    }

    /// <summary>Computes caption expiry duration as <c>clamp(2.5 s, chars × 60 ms, 7 s)</c> floored at <see cref="MinDisplayDuration"/>.</summary>
    public TimeSpan ComputeExpiryDuration(int characterCount)
    {
        int clampedChars = Math.Max(0, characterCount);
        long perCharTicks = PerCharExpiryDuration.Ticks;
        long scaledTicks;
        if (perCharTicks == 0 || clampedChars == 0)
        {
            scaledTicks = 0;
        }
        else if (clampedChars > MaxExpiryDuration.Ticks / perCharTicks)
        {
            scaledTicks = MaxExpiryDuration.Ticks;
        }
        else
        {
            scaledTicks = clampedChars * perCharTicks;
        }

        long minTicks = Math.Max(MinExpiryDuration.Ticks, MinDisplayDuration.Ticks);
        long maxTicks = Math.Max(MaxExpiryDuration.Ticks, minTicks);
        long clamped = Math.Clamp(scaledTicks, minTicks, maxTicks);
        return TimeSpan.FromTicks(clamped);
    }
}
