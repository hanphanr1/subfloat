using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SubFloat.App.Design;
using SubFloat.App.Infrastructure.Motion;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// Runs the caption motion catalog (<see cref="CaptionMotion"/>) on WPF elements. Every timeline is a frozen key-frame
/// animation with no <c>From</c>, started with <see cref="HandoffBehavior.SnapshotAndReplace"/>, so a new event retargets
/// from the current value. Timelines are built once per reduced-motion state (and plate opacity) and reused.
/// </summary>
public sealed class CaptionAnimator
{
    private const int KindCount = (int)CaptionMotionKind.PillHide + 1;
    private const int MaxSteps = 2;

    private readonly ReducedMotionService? _reducedMotion;
    private readonly AnimationTimeline?[] _timelines = new AnimationTimeline?[KindCount * MaxSteps];
    private AnimationTimeline? _plateShow;
    private double _plateShowOpacity = double.NaN;

    public CaptionAnimator(ReducedMotionService? reducedMotion) => _reducedMotion = reducedMotion;

    /// <summary>The property a target animates: an element's <c>Opacity</c>, a <c>TranslateTransform</c> or the tail layer's opacity.</summary>
    public static DependencyProperty Property(CaptionMotionTarget target) => target switch
    {
        CaptionMotionTarget.LineOffsetY => TranslateTransform.YProperty,
        CaptionMotionTarget.TailOpacity => DrawingGroup.OpacityProperty,
        _ => UIElement.OpacityProperty,
    };

    /// <summary>Drops the built timelines (reduced motion changed).</summary>
    public void Invalidate()
    {
        Array.Clear(_timelines);
        _plateShow = null;
        _plateShowOpacity = double.NaN;
    }

    /// <summary>The timeline for step <paramref name="index"/> of <paramref name="kind"/>; plate show targets <paramref name="plateOpacity"/>.</summary>
    public AnimationTimeline Timeline(CaptionMotionKind kind, int index, double plateOpacity = 1)
    {
        CaptionMotionStep step = CaptionMotion.Steps(kind)[index];
        if (kind == CaptionMotionKind.PlateShow)
        {
            if (_plateShow is null || _plateShowOpacity != plateOpacity)
            {
                _plateShow = Build(step, plateOpacity);
                _plateShowOpacity = plateOpacity;
            }

            return _plateShow;
        }

        int slot = ((int)kind * MaxSteps) + index;
        return _timelines[slot] ??= Build(step, step.To);
    }

    /// <summary>Runs a line motion. <paramref name="promotedFromOffset"/> and <paramref name="promotedFromOpacity"/> describe where line 2 was.</summary>
    public void RunLine(OutlinedCaptionLine line, CaptionMotionKind kind, double promotedFromOffset = 0, double promotedFromOpacity = 1)
    {
        ArgumentNullException.ThrowIfNull(line);
        switch (CaptionMotion.Start(kind))
        {
            case CaptionMotionStart.RiseBelow:
                Snap(line, UIElement.OpacityProperty, 0);
                Snap(line.Offset, TranslateTransform.YProperty, MotionPolicy.CaptionEnterRisePx);
                break;
            case CaptionMotionStart.SlotBelow:
                Snap(line, UIElement.OpacityProperty, promotedFromOpacity);
                Snap(line.Offset, TranslateTransform.YProperty, promotedFromOffset);
                break;
        }

        ReadOnlySpan<CaptionMotionStep> steps = CaptionMotion.Steps(kind);
        for (int i = 0; i < steps.Length; i++)
        {
            AnimationTimeline timeline = Timeline(kind, i);
            switch (steps[i].Target)
            {
                case CaptionMotionTarget.LineOffsetY:
                    line.Offset.BeginAnimation(TranslateTransform.YProperty, timeline, HandoffBehavior.SnapshotAndReplace);
                    break;
                case CaptionMotionTarget.TailOpacity:
                    line.TailLayer.BeginAnimation(DrawingGroup.OpacityProperty, timeline, HandoffBehavior.SnapshotAndReplace);
                    break;
                default:
                    line.BeginAnimation(UIElement.OpacityProperty, timeline, HandoffBehavior.SnapshotAndReplace);
                    break;
            }
        }
    }

    /// <summary>Fades the plate, the pill or the badge.</summary>
    public void Fade(UIElement element, CaptionMotionKind kind, double plateOpacity = 1)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.BeginAnimation(UIElement.OpacityProperty, Timeline(kind, 0, plateOpacity), HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>Stops any animation on <paramref name="property"/> and sets <paramref name="value"/> at once.</summary>
    public static void Snap(IAnimatable target, DependencyProperty property, double value)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.HasAnimatedProperties)
        {
            target.BeginAnimation(property, null);
        }

        if (target is DependencyObject dependency && !Equals(dependency.GetValue(property), value))
        {
            dependency.SetValue(property, value);
        }
    }

    private AnimationTimeline Build(in CaptionMotionStep step, double to)
    {
        KeySpline spline = step.Curve == CaptionMotionCurve.Move ? MotionAnimations.MoveSpline : MotionAnimations.EnterSpline;
        return MotionAnimations.CreateTo(to, step.Duration, step.Kind, spline, _reducedMotion);
    }
}
