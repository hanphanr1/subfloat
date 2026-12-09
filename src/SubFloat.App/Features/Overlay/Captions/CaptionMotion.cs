using SubFloat.App.Design;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Captions.Presentation;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>The line-level and chrome events that move (SPEC §5.1). Everything else changes instantly.</summary>
public enum CaptionMotionKind
{
    None,

    /// <summary>A new line fades in with a 6 px rise.</summary>
    Enter,

    /// <summary>Line 2 slides up into line 1.</summary>
    Promote,

    /// <summary>An expired line fades out.</summary>
    Expire,

    /// <summary>The unstable tail became committed without changing: it settles from 60 % to full opacity.</summary>
    TailSettle,

    PlateShow,
    PlateHide,
    PillShow,
    PillHide,

    /// <summary>Append-only entrance for newly appended words/tail on the active line (prefix stays rock-steady).</summary>
    WordAppend,

    /// <summary>Smooth in-place crossfade when provisional translation is refined or finalized in the same slot.</summary>
    Crossfade,

    /// <summary>Smooth silence fade-out when no speech has arrived for the auto-hide threshold.</summary>
    SilenceHide,

    /// <summary>Crisp wake-up fade-in when speech resumes after silence auto-hide.</summary>
    SilenceWake,
}

/// <summary>What a step animates. Every target is an <c>Opacity</c> or a <c>RenderTransform</c> value.</summary>
public enum CaptionMotionTarget
{
    LineOpacity,
    LineOffsetY,
    TailOpacity,
    PlateOpacity,
    PillOpacity,
    AppendOpacity,
    AppendOffsetY,
    OutgoingOpacity,
}

public enum CaptionMotionCurve
{
    /// <summary>KeySpline <c>0.23,1,0.32,1</c>: entering and leaving.</summary>
    Enter,

    /// <summary>KeySpline <c>0.77,0,0.175,1</c>: an on-screen move.</summary>
    Move,
}

/// <summary>Where a line starts before it animates. Set as the current value, never as a <c>From</c>.</summary>
public enum CaptionMotionStart
{
    /// <summary>Retarget from wherever the line is now.</summary>
    Current,

    /// <summary>Invisible, 6 px below its slot.</summary>
    RiseBelow,

    /// <summary>One line slot lower (it was line 2), plus any offset it still had there.</summary>
    SlotBelow,
}

/// <summary>One animation: target value, designed duration and curve. <see cref="To"/> of plate opacity is a fraction of the setting.</summary>
public readonly record struct CaptionMotionStep(
    CaptionMotionTarget Target,
    double To,
    TimeSpan Duration,
    CaptionMotionCurve Curve,
    MotionKind Kind);

/// <summary>The caption motion catalog of SPEC §5.1 as data, so the rules are checked without WPF.</summary>
public static class CaptionMotion
{
    public const double TailOpacity = MotionPolicy.UnstableTailOpacity;

    private static readonly CaptionMotionStep[] EnterSteps =
    [
        new(CaptionMotionTarget.LineOpacity, 1, MotionPolicy.CaptionEnter, CaptionMotionCurve.Enter, MotionKind.Opacity),
        new(CaptionMotionTarget.LineOffsetY, 0, MotionPolicy.CaptionEnter, CaptionMotionCurve.Enter, MotionKind.Transform),
    ];

    private static readonly CaptionMotionStep[] PromoteSteps =
    [
        new(CaptionMotionTarget.LineOffsetY, 0, MotionPolicy.CaptionPromote, CaptionMotionCurve.Move, MotionKind.Transform),
    ];

    private static readonly CaptionMotionStep[] ExpireSteps =
    [
        new(CaptionMotionTarget.LineOpacity, 0, MotionPolicy.CaptionExit, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    private static readonly CaptionMotionStep[] TailSettleSteps =
    [
        new(CaptionMotionTarget.TailOpacity, 1, MotionPolicy.CaptionTailSettle, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    private static readonly CaptionMotionStep[] PlateShowSteps =
    [
        new(CaptionMotionTarget.PlateOpacity, 1, MotionPolicy.CaptionEnter, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    private static readonly CaptionMotionStep[] PlateHideSteps =
    [
        new(CaptionMotionTarget.PlateOpacity, 0, MotionPolicy.CaptionExit, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    private static readonly CaptionMotionStep[] PillShowSteps =
    [
        new(CaptionMotionTarget.PillOpacity, 1, MotionPolicy.PopoverEnter, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    private static readonly CaptionMotionStep[] PillHideSteps =
    [
        new(CaptionMotionTarget.PillOpacity, 0, MotionPolicy.PopoverExit, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    private static readonly CaptionMotionStep[] WordAppendSteps =
    [
        new(CaptionMotionTarget.AppendOpacity, 1, MotionPolicy.CaptionWordEnter, CaptionMotionCurve.Enter, MotionKind.Opacity),
        new(CaptionMotionTarget.AppendOffsetY, 0, MotionPolicy.CaptionWordEnter, CaptionMotionCurve.Enter, MotionKind.Transform),
    ];

    private static readonly CaptionMotionStep[] CrossfadeSteps =
    [
        new(CaptionMotionTarget.LineOpacity, 1, MotionPolicy.CaptionCrossfade, CaptionMotionCurve.Enter, MotionKind.Opacity),
        new(CaptionMotionTarget.OutgoingOpacity, 0, MotionPolicy.CaptionCrossfade, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    private static readonly CaptionMotionStep[] SilenceHideSteps =
    [
        new(CaptionMotionTarget.LineOpacity, 0, MotionPolicy.OverlayAutoHide, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    private static readonly CaptionMotionStep[] SilenceWakeSteps =
    [
        new(CaptionMotionTarget.LineOpacity, 1, MotionPolicy.OverlayWake, CaptionMotionCurve.Enter, MotionKind.Opacity),
    ];

    public static ReadOnlySpan<CaptionMotionStep> Steps(CaptionMotionKind kind) => kind switch
    {
        CaptionMotionKind.Enter => EnterSteps,
        CaptionMotionKind.Promote => PromoteSteps,
        CaptionMotionKind.Expire => ExpireSteps,
        CaptionMotionKind.TailSettle => TailSettleSteps,
        CaptionMotionKind.PlateShow => PlateShowSteps,
        CaptionMotionKind.PlateHide => PlateHideSteps,
        CaptionMotionKind.PillShow => PillShowSteps,
        CaptionMotionKind.PillHide => PillHideSteps,
        CaptionMotionKind.WordAppend => WordAppendSteps,
        CaptionMotionKind.Crossfade => CrossfadeSteps,
        CaptionMotionKind.SilenceHide => SilenceHideSteps,
        CaptionMotionKind.SilenceWake => SilenceWakeSteps,
        _ => [],
    };

    public static CaptionMotionStart Start(CaptionMotionKind kind) => kind switch
    {
        CaptionMotionKind.Enter => CaptionMotionStart.RiseBelow,
        CaptionMotionKind.Promote => CaptionMotionStart.SlotBelow,
        _ => CaptionMotionStart.Current,
    };

    public static bool IsTransform(CaptionMotionTarget target) =>
        target is CaptionMotionTarget.LineOffsetY or CaptionMotionTarget.AppendOffsetY;

    public static (double X1, double Y1, double X2, double Y2) SplinePoints(CaptionMotionCurve curve) =>
        curve == CaptionMotionCurve.Move ? MotionPolicy.MoveSplinePoints : MotionPolicy.EnterSplinePoints;

    /// <summary>The duration to run: reduced motion makes movement instant and caps fades at 80 ms.</summary>
    public static TimeSpan Resolve(in CaptionMotionStep step, ReducedMotionService? reducedMotion)
    {
        TimeSpan effective = MotionPolicy.Resolve(step.Duration, step.Kind, reducedMotion);
        return effective > MotionPolicy.MaxAllowedDuration ? MotionPolicy.MaxAllowedDuration : effective;
    }
}

/// <summary>Decides which motion a line slot gets when a snapshot replaces the previous one (SPEC §5.1 caption rules).</summary>
public static class CaptionMotionPlanner
{
    /// <param name="slot">0 = line 1 (top), 1 = line 2.</param>
    /// <param name="previous">What this slot showed before.</param>
    /// <param name="previousLineTwo">What line 2 of the same track showed before (the line a scroll promotes).</param>
    /// <param name="next">What this slot shows now.</param>
    /// <param name="transition">The track transition of the new snapshot.</param>
    /// <param name="isTranslation">True for the translation (VI) track so in-place refinements crossfade smoothly.</param>
    public static CaptionMotionKind ForSlot(
        int slot,
        in CaptionLine previous,
        in CaptionLine previousLineTwo,
        in CaptionLine next,
        CaptionTrackTransition transition,
        bool isTranslation = false)
    {
        if (next.IsEmpty)
        {
            return !previous.IsEmpty && transition is CaptionTrackTransition.Expired or CaptionTrackTransition.Cleared
                ? CaptionMotionKind.Expire
                : CaptionMotionKind.None;
        }

        if (transition == CaptionTrackTransition.ModeChanged)
        {
            return CaptionMotionKind.None;
        }

        if (!previous.IsEmpty && previous.LineId == next.LineId)
        {
            if (string.Equals(previous.Text, next.Text, StringComparison.Ordinal))
            {
                // Identical text (e.g. unstable tail becoming committed): zero flicker or settle flash.
                return CaptionMotionKind.None;
            }

            if (IsWordAppend(previous.Text, next.Text))
            {
                return CaptionMotionKind.WordAppend;
            }

            return isTranslation ? CaptionMotionKind.Crossfade : CaptionMotionKind.None;
        }

        if (transition == CaptionTrackTransition.Updated
            && isTranslation
            && !previous.IsEmpty
            && !string.Equals(previous.Text, next.Text, StringComparison.Ordinal))
        {
            return IsWordAppend(previous.Text, next.Text)
                ? CaptionMotionKind.WordAppend
                : CaptionMotionKind.Crossfade;
        }

        return transition switch
        {
            CaptionTrackTransition.LineScrolled when slot == 0 && !previousLineTwo.IsEmpty && previousLineTwo.LineId == next.LineId =>
                CaptionMotionKind.Promote,
            CaptionTrackTransition.LineScrolled or CaptionTrackTransition.LineAdded => CaptionMotionKind.Enter,
            _ => CaptionMotionKind.None,
        };
    }

    /// <summary>True when <paramref name="next"/> strictly extends <paramref name="previous"/> with new non-empty trailing characters.</summary>
    public static bool IsWordAppend(string? previous, string? next) =>
        !string.IsNullOrEmpty(previous)
        && !string.IsNullOrEmpty(next)
        && next.Length > previous.Length
        && next.StartsWith(previous, StringComparison.Ordinal);
}
