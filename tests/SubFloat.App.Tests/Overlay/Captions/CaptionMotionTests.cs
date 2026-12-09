using SubFloat.App.Design;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

public sealed class CaptionMotionTests
{
    private static readonly CaptionLine Empty = CaptionLine.Empty;

    [Fact]
    public void Appending_words_to_an_active_line_plans_append_only_word_motion_except_on_mode_change()
    {
        CaptionLine before = Line(7, "xin chào", tailFrom: 4);
        CaptionLine after = Line(7, "xin chào các bạn", tailFrom: 9);

        Assert.Equal(CaptionMotionKind.WordAppend, CaptionMotionPlanner.ForSlot(0, before, Empty, after, CaptionTrackTransition.Updated));
        Assert.Equal(CaptionMotionKind.WordAppend, CaptionMotionPlanner.ForSlot(1, before, Empty, after, CaptionTrackTransition.Updated));
        Assert.Equal(CaptionMotionKind.None, CaptionMotionPlanner.ForSlot(0, before, Empty, after, CaptionTrackTransition.ModeChanged));
    }

    [Fact]
    public void A_source_revision_updates_in_place_while_a_translation_refinement_crossfades()
    {
        CaptionLine partial = Line(3, "the quick brown", tailFrom: 10);
        CaptionLine revised = Line(3, "the quick round", tailFrom: -1);

        Assert.Equal(CaptionMotionKind.None, CaptionMotionPlanner.ForSlot(0, partial, Empty, revised, CaptionTrackTransition.Updated, isTranslation: false));
        Assert.Equal(CaptionMotionKind.Crossfade, CaptionMotionPlanner.ForSlot(0, partial, Empty, revised, CaptionTrackTransition.Updated, isTranslation: true));
    }

    [Fact]
    public void An_unstable_tail_that_becomes_committed_changes_brush_without_settle_flash()
    {
        CaptionLine partial = Line(3, "hello world", tailFrom: 6);
        CaptionLine final = Line(3, "hello world", tailFrom: -1);

        Assert.Equal(CaptionMotionKind.None, CaptionMotionPlanner.ForSlot(1, partial, Empty, final, CaptionTrackTransition.Updated));
    }

    [Fact]
    public void A_new_line_enters()
    {
        CaptionLine added = Line(8, "next line", tailFrom: -1);

        Assert.Equal(CaptionMotionKind.Enter, CaptionMotionPlanner.ForSlot(1, Empty, Empty, added, CaptionTrackTransition.LineAdded));
        Assert.Equal(CaptionMotionKind.Enter, CaptionMotionPlanner.ForSlot(0, Empty, Empty, added, CaptionTrackTransition.LineAdded));
    }

    [Fact]
    public void Line_two_moving_to_line_one_slides_and_the_new_line_two_enters()
    {
        CaptionLine one = Line(1, "first", tailFrom: -1);
        CaptionLine two = Line(2, "second", tailFrom: -1);
        CaptionLine three = Line(3, "third", tailFrom: -1);

        Assert.Equal(CaptionMotionKind.Promote, CaptionMotionPlanner.ForSlot(0, one, two, two, CaptionTrackTransition.LineScrolled));
        Assert.Equal(CaptionMotionKind.Enter, CaptionMotionPlanner.ForSlot(1, two, two, three, CaptionTrackTransition.LineScrolled));
    }

    [Fact]
    public void A_jump_of_two_lines_enters_both_instead_of_sliding_a_line_that_was_never_below()
    {
        CaptionLine one = Line(1, "first", tailFrom: -1);
        CaptionLine two = Line(2, "second", tailFrom: -1);
        CaptionLine four = Line(4, "fourth", tailFrom: -1);

        Assert.Equal(CaptionMotionKind.Enter, CaptionMotionPlanner.ForSlot(0, one, two, four, CaptionTrackTransition.LineScrolled));
    }

    [Theory]
    [InlineData(CaptionTrackTransition.Expired)]
    [InlineData(CaptionTrackTransition.Cleared)]
    public void Expiry_fades_visible_lines_out(CaptionTrackTransition transition)
    {
        CaptionLine shown = Line(4, "bye", tailFrom: -1);

        Assert.Equal(CaptionMotionKind.Expire, CaptionMotionPlanner.ForSlot(0, shown, Empty, Empty, transition));
        Assert.Equal(CaptionMotionKind.None, CaptionMotionPlanner.ForSlot(0, Empty, Empty, Empty, transition));
    }

    [Theory]
    [InlineData(CaptionTrackTransition.ModeChanged)]
    [InlineData(CaptionTrackTransition.Updated)]
    [InlineData(CaptionTrackTransition.None)]
    public void Mode_switches_and_relayouts_are_instant(CaptionTrackTransition transition)
    {
        CaptionLine before = Line(4, "before", tailFrom: -1);
        CaptionLine after = Line(9, "after relayout", tailFrom: -1);

        Assert.Equal(CaptionMotionKind.None, CaptionMotionPlanner.ForSlot(0, before, Empty, after, transition));
        Assert.Equal(CaptionMotionKind.None, CaptionMotionPlanner.ForSlot(0, Empty, Empty, after, transition));
        Assert.Equal(CaptionMotionKind.None, CaptionMotionPlanner.ForSlot(0, before, Empty, Empty, transition));
    }

    public static TheoryData<CaptionMotionKind> AnimatedKinds()
    {
        var data = new TheoryData<CaptionMotionKind>();
        foreach (CaptionMotionKind kind in Enum.GetValues<CaptionMotionKind>())
        {
            if (kind != CaptionMotionKind.None)
            {
                data.Add(kind);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AnimatedKinds))]
    public void Every_step_animates_only_opacity_or_a_transform_within_300_ms(CaptionMotionKind kind)
    {
        ReadOnlySpan<CaptionMotionStep> steps = CaptionMotion.Steps(kind);

        Assert.False(steps.IsEmpty);
        foreach (CaptionMotionStep step in steps)
        {
            Assert.True(step.Duration > TimeSpan.Zero && step.Duration <= MotionPolicy.MaxAllowedDuration, $"{kind} {step.Target} {step.Duration}");
            Assert.Equal(CaptionMotion.IsTransform(step.Target) ? MotionKind.Transform : MotionKind.Opacity, step.Kind);
        }
    }

    [Fact]
    public void Step_values_follow_the_design_contract()
    {
        CaptionMotionStep[] enter = CaptionMotion.Steps(CaptionMotionKind.Enter).ToArray();
        Assert.Contains(enter, s => s is { Target: CaptionMotionTarget.LineOpacity, To: 1 } && s.Duration == MotionPolicy.CaptionEnter && s.Curve == CaptionMotionCurve.Enter);
        Assert.Contains(enter, s => s is { Target: CaptionMotionTarget.LineOffsetY, To: 0 } && s.Duration == MotionPolicy.CaptionEnter && s.Curve == CaptionMotionCurve.Enter);
        Assert.Equal(CaptionMotionStart.RiseBelow, CaptionMotion.Start(CaptionMotionKind.Enter));
        Assert.Equal(6.0, MotionPolicy.CaptionEnterRisePx);

        CaptionMotionStep promote = Assert.Single(CaptionMotion.Steps(CaptionMotionKind.Promote).ToArray());
        Assert.Equal(CaptionMotionTarget.LineOffsetY, promote.Target);
        Assert.Equal(MotionPolicy.CaptionPromote, promote.Duration);
        Assert.Equal(CaptionMotionCurve.Move, promote.Curve);
        Assert.Equal(CaptionMotionStart.SlotBelow, CaptionMotion.Start(CaptionMotionKind.Promote));

        CaptionMotionStep expire = Assert.Single(CaptionMotion.Steps(CaptionMotionKind.Expire).ToArray());
        Assert.Equal((CaptionMotionTarget.LineOpacity, 0.0, MotionPolicy.CaptionExit), (expire.Target, expire.To, expire.Duration));

        CaptionMotionStep settle = Assert.Single(CaptionMotion.Steps(CaptionMotionKind.TailSettle).ToArray());
        Assert.Equal((CaptionMotionTarget.TailOpacity, 1.0, MotionPolicy.CaptionTailSettle), (settle.Target, settle.To, settle.Duration));

        Assert.True(CaptionMotion.Steps(CaptionMotionKind.PlateHide)[0].Duration < CaptionMotion.Steps(CaptionMotionKind.PlateShow)[0].Duration);
        Assert.True(CaptionMotion.Steps(CaptionMotionKind.PillHide)[0].Duration < CaptionMotion.Steps(CaptionMotionKind.PillShow)[0].Duration);
    }

    [Fact]
    public void Curves_are_the_spec_key_splines()
    {
        Assert.Equal((0.23, 1.0, 0.32, 1.0), CaptionMotion.SplinePoints(CaptionMotionCurve.Enter));
        Assert.Equal((0.77, 0.0, 0.175, 1.0), CaptionMotion.SplinePoints(CaptionMotionCurve.Move));
    }

    [Theory]
    [MemberData(nameof(AnimatedKinds))]
    public void Reduced_motion_makes_movement_instant_and_caps_fades_at_80_ms(CaptionMotionKind kind)
    {
        using var reduced = new ReducedMotionService(new FixedAnimations(enabled: true), ReducedMotionPreference.On);

        foreach (CaptionMotionStep step in CaptionMotion.Steps(kind))
        {
            TimeSpan effective = CaptionMotion.Resolve(step, reduced);
            if (step.Kind == MotionKind.Transform)
            {
                Assert.Equal(TimeSpan.Zero, effective);
            }
            else
            {
                Assert.InRange(effective, TimeSpan.Zero, ReducedMotionService.MaxReducedFade);
            }
        }
    }

    [Fact]
    public void Without_reduced_motion_the_designed_durations_are_used()
    {
        using var normal = new ReducedMotionService(new FixedAnimations(enabled: true), ReducedMotionPreference.Off);

        foreach (CaptionMotionStep step in CaptionMotion.Steps(CaptionMotionKind.Enter))
        {
            Assert.Equal(step.Duration, CaptionMotion.Resolve(step, normal));
            Assert.Equal(step.Duration, CaptionMotion.Resolve(step, null));
        }
    }

    [Fact]
    public void The_unstable_tail_sits_at_seventy_five_percent_of_the_committed_text() =>
        Assert.Equal(0.75, CaptionMotion.TailOpacity, 6);

    internal static CaptionLine Line(long id, string text, int tailFrom)
    {
        int committed = tailFrom < 0 ? text.Length : tailFrom;
        return new CaptionLine(
            id,
            text,
            new CaptionTextSpan(0, committed),
            new CaptionTextSpan(committed, text.Length - committed),
            text.Length,
            SegmentId: 1);
    }

    internal sealed class FixedAnimations(bool enabled) : ISystemAnimationSource
    {
        public bool AnimationsEnabled { get; } = enabled;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }
}
