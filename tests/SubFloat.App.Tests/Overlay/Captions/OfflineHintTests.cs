using SubFloat.App.Features.Overlay.Captions;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

public sealed class OfflineHintTests
{
    [Fact]
    public void Hint_shows_once_for_eight_seconds_on_a_single_one_shot_timer()
    {
        var clock = new HintClock();
        int expired = 0;
        using var schedule = new OfflineHintSchedule(clock, () => expired++);
        Assert.Equal(0, clock.ActiveTimers);

        Assert.True(schedule.Update(applies: true));
        Assert.True(schedule.Update(applies: true));
        Assert.Equal(1, clock.ActiveTimers);
        Assert.Equal(1, clock.CreatedTimers);

        clock.Advance(OfflineHintSchedule.Duration - TimeSpan.FromMilliseconds(1));
        Assert.True(schedule.IsVisible);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.False(schedule.IsVisible);
        Assert.Equal(1, expired);
        Assert.Equal(0, clock.ActiveTimers);
        Assert.False(schedule.IsTimerArmed);

        // Once per run: a later caption start does not show it again, and nothing ticks while idle.
        Assert.False(schedule.Update(applies: false));
        Assert.False(schedule.Update(applies: true));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, expired);
        Assert.Equal(1, clock.CreatedTimers);
    }

    [Fact]
    public void Hint_hides_at_once_when_it_stops_applying_and_never_returns()
    {
        var clock = new HintClock();
        int expired = 0;
        using var schedule = new OfflineHintSchedule(clock, () => expired++);
        Assert.True(schedule.Update(applies: true));
        clock.Advance(TimeSpan.FromSeconds(2));

        // A MiniMax key was saved, or the mode switched to source only.
        Assert.False(schedule.Update(applies: false));
        Assert.Equal(0, clock.ActiveTimers);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(0, expired);
        Assert.False(schedule.Update(applies: true));
    }

    [Fact]
    public void Dispose_drops_the_timer_and_later_updates_do_nothing()
    {
        var clock = new HintClock();
        var schedule = new OfflineHintSchedule(clock, () => throw new InvalidOperationException("never called"));
        schedule.Update(applies: true);

        schedule.Dispose();

        Assert.Equal(0, clock.ActiveTimers);
        Assert.False(schedule.Update(applies: true));
        clock.Advance(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_failing_expiry_subscriber_never_escapes_to_the_timer_thread()
    {
        var clock = new HintClock();
        using var schedule = new OfflineHintSchedule(clock, () => throw new InvalidOperationException("subscriber failed"));
        schedule.Update(applies: true);

        clock.Advance(OfflineHintSchedule.Duration);

        Assert.False(schedule.IsVisible);
    }

    [Fact]
    public void Overlay_badge_shows_the_hint_text_and_a_translation_issue_takes_precedence()
    {
        var localizer = new Localizer();
        var vm = new CaptionOverlayViewModel(localizer);
        vm.AttachPresenter();
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(1, CaptionMode.Dual, source: ["hello"], translation: ["xin chào"]));
        Assert.False(vm.IsBadgeVisible);

        Assert.Equal(CaptionChanges.Badge, vm.SetOfflineHint(true));
        Assert.True(vm.IsBadgeVisible);
        Assert.Equal(CaptionMotionKind.PillShow, vm.BadgeMotion);
        Assert.Equal(localizer["Translation", "Hint_OfflineBasic"], vm.BadgeText);
        Assert.Equal(CaptionChanges.None, vm.SetOfflineHint(true));

        Assert.Equal(CaptionChanges.Badge, vm.SetAppTranslationIssue(true));
        Assert.True(vm.IsBadgeVisible);
        Assert.Equal(localizer[OverlayCopy.Area, OverlayCopy.BadgeSourceOnly], vm.BadgeText);
        vm.SetAppTranslationIssue(false);
        Assert.Equal(localizer["Translation", "Hint_OfflineBasic"], vm.BadgeText);

        Assert.Equal(CaptionChanges.Badge, vm.SetOfflineHint(false));
        Assert.False(vm.IsBadgeVisible);
        Assert.Equal(CaptionMotionKind.PillHide, vm.BadgeMotion);
    }

    [Fact]
    public void Overlay_hint_stays_hidden_in_source_mode_and_without_captions()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());
        vm.SetOfflineHint(true);
        Assert.False(vm.IsBadgeVisible);

        vm.AttachPresenter();
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(1, CaptionMode.Source, source: ["hello"]));
        Assert.False(vm.IsBadgeVisible);

        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(2, CaptionMode.Dual, source: ["hello"], translation: ["xin chào"]));
        Assert.True(vm.IsBadgeVisible);
    }

    /// <summary>Manual time: one-shot timers fire as the clock is advanced.</summary>
    private sealed class HintClock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);

        public int ActiveTimers => _timers.Count;

        public int CreatedTimers { get; private set; }

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            _timers.Add(timer);
            CreatedTimers++;
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            DateTimeOffset target = _now + by;
            while (_timers.Where(t => t.DueAt <= target).MinBy(t => t.DueAt) is { } next)
            {
                _now = next.DueAt!.Value;
                next.Fire();
            }

            _now = target;
        }

        private sealed class Timer(HintClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }

            public void Fire()
            {
                DueAt = null;
                callback(state);
            }

            public void Dispose()
            {
                DueAt = null;
                clock._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
