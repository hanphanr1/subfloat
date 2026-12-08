using System.Collections.Immutable;
using SubFloat.Core.Settings;

namespace SubFloat.Core.Captions.Presentation;

/// <summary>Measures the advance width of a text span in layout units (pixels from WPF glyph advances, or cells fallback).</summary>
public delegate double CaptionTextWidthMeasurer(ReadOnlySpan<char> text);

/// <summary>Half-open character span within a <see cref="CaptionLine.Text"/> string.</summary>
public readonly record struct CaptionTextSpan(int Start, int Length)
{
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
    public static CaptionLine Empty => new(0, string.Empty, default, default, 0, 0, false);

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
    string? Language,
    bool TailAttached = false);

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
    bool IsRefinement = false,
    long? RefinementStartSegmentId = null);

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
    public CaptionMode Mode { get; init; } = CaptionMode.Dual;

    public int CellsPerLine { get; init; } = 42;

    /// <summary>Optional glyph-advance width measurer (e.g. WPF <c>GlyphTypeface</c>); when null, falls back to <see cref="CellsPerLine"/>.</summary>
    public CaptionTextWidthMeasurer? MeasureWidth { get; init; }

    /// <summary>Maximum line advance width in the units returned by <see cref="MeasureWidth"/> (ignored when <= 0).</summary>
    public double MaxLineWidth { get; init; }

    public string TargetLanguage { get; init; } = "vi";

    public TimeSpan MinDisplayDuration { get; init; } = TimeSpan.FromMilliseconds(1_200);

    public TimeSpan MinExpiryDuration { get; init; } = TimeSpan.FromMilliseconds(2_500);

    public TimeSpan MaxExpiryDuration { get; init; } = TimeSpan.FromMilliseconds(7_000);

    public TimeSpan PerCharExpiryDuration { get; init; } = TimeSpan.FromMilliseconds(60);

    public TimeSpan SilencePillDuration { get; init; } = TimeSpan.FromMilliseconds(3_000);

    /// <summary>
    /// In Translation mode, how long a new segment's source may wait for its first translation before its live source
    /// line is shown on the translation track (dimmed), so the overlay is never blank while speech plays.
    /// </summary>
    public TimeSpan SourceTailDelay { get; init; } = TimeSpan.FromMilliseconds(600);

    internal void Validate()
    {
        if (SourceTailDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(SourceTailDelay), SourceTailDelay, "SourceTailDelay cannot be negative.");
        }

        if (CellsPerLine <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(CellsPerLine), CellsPerLine, "CellsPerLine must be positive.");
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

    internal TimeSpan ComputeExpiryDuration(int characterCount)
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
        return TimeSpan.FromTicks(Math.Clamp(scaledTicks, minTicks, maxTicks));
    }
}
