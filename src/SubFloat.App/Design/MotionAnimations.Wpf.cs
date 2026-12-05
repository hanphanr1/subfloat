using System.Windows;
using System.Windows.Media.Animation;
using SubFloat.App.Infrastructure.Motion;

namespace SubFloat.App.Design;

/// <summary>
/// Builds interruptible, compositor-only WPF animations (Opacity / RenderTransform) that honour
/// <see cref="ReducedMotionService"/> and SPEC §5.1 easing curves without setting <c>From</c>.
/// </summary>
public static class MotionAnimations
{
    public static KeySpline EnterSpline { get; } = CreateFrozenSpline(MotionPolicy.EnterSplinePoints);

    public static KeySpline MoveSpline { get; } = CreateFrozenSpline(MotionPolicy.MoveSplinePoints);

    /// <summary>
    /// Creates an interruptible (no <c>From</c>) spline animation to <paramref name="to"/>.
    /// Honouring <paramref name="reducedMotion"/> collapses transforms to 0 ms and caps opacity fades at 80 ms.
    /// </summary>
    public static DoubleAnimationUsingKeyFrames CreateTo(
        double to,
        TimeSpan designedDuration,
        MotionKind kind,
        KeySpline spline,
        ReducedMotionService? reducedMotion = null)
    {
        ArgumentNullException.ThrowIfNull(spline);

        TimeSpan effective = MotionPolicy.Resolve(designedDuration, kind, reducedMotion);
        if (effective > MotionPolicy.MaxAllowedDuration)
        {
            effective = MotionPolicy.MaxAllowedDuration;
        }

        var animation = new DoubleAnimationUsingKeyFrames();
        if (effective <= TimeSpan.Zero)
        {
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        }
        else
        {
            animation.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(effective), spline));
        }

        animation.Freeze();
        return animation;
    }

    private static KeySpline CreateFrozenSpline((double X1, double Y1, double X2, double Y2) pts)
    {
        var spline = new KeySpline(pts.X1, pts.Y1, pts.X2, pts.Y2);
        spline.Freeze();
        return spline;
    }
}
