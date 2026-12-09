using SubFloat.App.Infrastructure.Motion;

namespace SubFloat.App.Design;

/// <summary>
/// Canonical WPF motion durations, curves and limits (SPEC §5.1, §5.4 gate item 10).
/// Every duration is strictly &lt;= 300 ms, exit is faster than enter, and animations target
/// compositor-only properties (<c>Opacity</c> and <c>RenderTransform</c>) with no <c>From</c> value.
/// </summary>
public static class MotionPolicy
{
    public static readonly TimeSpan MaxAllowedDuration = TimeSpan.FromMilliseconds(300);

    public static readonly TimeSpan Instant = TimeSpan.Zero;
    public static readonly TimeSpan ReducedFade = ReducedMotionService.MaxReducedFade;
    public static readonly TimeSpan Press = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan PopoverEnter = TimeSpan.FromMilliseconds(160);
    public static readonly TimeSpan PopoverExit = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan PageEnter = TimeSpan.FromMilliseconds(240);
    public static readonly TimeSpan PageExit = TimeSpan.FromMilliseconds(180);
    public static readonly TimeSpan DialogEnter = TimeSpan.FromMilliseconds(260);
    public static readonly TimeSpan DialogExit = TimeSpan.FromMilliseconds(200);

    public static readonly TimeSpan CaptionEnter = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan CaptionWordEnter = TimeSpan.FromMilliseconds(140);
    public static readonly TimeSpan CaptionPromote = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan CaptionCrossfade = TimeSpan.FromMilliseconds(160);
    public static readonly TimeSpan CaptionExit = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan CaptionTailSettle = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan OverlayAutoHide = TimeSpan.FromMilliseconds(240);
    public static readonly TimeSpan OverlayWake = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan OverlayHoverEnter = TimeSpan.FromMilliseconds(140);
    public static readonly TimeSpan OverlayHoverExit = TimeSpan.FromMilliseconds(110);

    public static readonly TimeSpan SpinnerDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan SpinnerMinVisible = TimeSpan.FromMilliseconds(400);

    public const double CaptionEnterRisePx = 6.0;
    public const double CaptionWordEnterRisePx = 4.0;
    public const double UnstableTailOpacity = 0.75;
    public const double PressScale = 0.97;
    public const double PopoverEnterScale = 0.96;

    /// <summary>Enter curve KeySpline control points: <c>0.23,1,0.32,1</c>.</summary>
    public static readonly (double X1, double Y1, double X2, double Y2) EnterSplinePoints = (0.23, 1.0, 0.32, 1.0);

    /// <summary>On-screen move curve KeySpline control points: <c>0.77,0,0.175,1</c>.</summary>
    public static readonly (double X1, double Y1, double X2, double Y2) MoveSplinePoints = (0.77, 0.0, 0.175, 1.0);

    /// <summary>Resolves the effective duration for an animation, honouring reduced motion when active.</summary>
    public static TimeSpan Resolve(TimeSpan designed, MotionKind kind, ReducedMotionService? reducedMotion) =>
        reducedMotion is null ? designed : reducedMotion.Duration(designed, kind);
}
