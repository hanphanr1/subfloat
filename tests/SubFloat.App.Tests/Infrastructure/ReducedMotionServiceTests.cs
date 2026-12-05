using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure;

public sealed class ReducedMotionServiceTests
{
    private readonly FakeAnimationSource _system = new() { AnimationsEnabled = true };

    [Theory]
    [InlineData(ReducedMotionPreference.System, true, false)]
    [InlineData(ReducedMotionPreference.System, false, true)]
    [InlineData(ReducedMotionPreference.On, true, true)]
    [InlineData(ReducedMotionPreference.On, false, true)]
    [InlineData(ReducedMotionPreference.Off, true, false)]
    [InlineData(ReducedMotionPreference.Off, false, false)]
    public void The_effective_state_combines_the_setting_and_windows(ReducedMotionPreference preference, bool windowsAnimations, bool expected)
    {
        _system.AnimationsEnabled = windowsAnimations;
        using var service = new ReducedMotionService(_system, preference);

        Assert.Equal(expected, service.IsReduced);
    }

    [Fact]
    public void Turning_windows_animations_off_raises_changed_once()
    {
        using var service = new ReducedMotionService(_system, ReducedMotionPreference.System);
        var seen = new List<bool>();
        service.Changed += (_, reduced) => seen.Add(reduced);

        _system.Set(false);
        _system.Set(false);

        Assert.Equal([true], seen);
        Assert.True(service.IsReduced);
    }

    [Fact]
    public void A_windows_change_is_ignored_while_the_setting_overrides_it()
    {
        using var service = new ReducedMotionService(_system, ReducedMotionPreference.Off);
        int raised = 0;
        service.Changed += (_, _) => raised++;

        _system.Set(false);

        Assert.Equal(0, raised);
        Assert.False(service.IsReduced);
    }

    [Fact]
    public void Changing_the_setting_raises_changed_only_when_the_result_changes()
    {
        using var service = new ReducedMotionService(_system, ReducedMotionPreference.System);
        var seen = new List<bool>();
        service.Changed += (_, reduced) => seen.Add(reduced);

        service.Preference = ReducedMotionPreference.Off; // still not reduced
        service.Preference = ReducedMotionPreference.On;
        service.Preference = ReducedMotionPreference.System;

        Assert.Equal([true, false], seen);
    }

    [Fact]
    public void Full_motion_keeps_the_designed_durations()
    {
        using var service = new ReducedMotionService(_system, ReducedMotionPreference.Off);

        Assert.Equal(TimeSpan.FromMilliseconds(150), service.Duration(TimeSpan.FromMilliseconds(150), MotionKind.Transform));
        Assert.Equal(TimeSpan.FromMilliseconds(150), service.Duration(TimeSpan.FromMilliseconds(150), MotionKind.Opacity));
    }

    [Fact]
    public void Reduced_motion_zeroes_movement_and_caps_fades_at_80_ms()
    {
        using var service = new ReducedMotionService(_system, ReducedMotionPreference.On);

        Assert.Equal(TimeSpan.Zero, service.Duration(TimeSpan.FromMilliseconds(150), MotionKind.Transform));
        Assert.Equal(TimeSpan.FromMilliseconds(80), service.Duration(TimeSpan.FromMilliseconds(150), MotionKind.Opacity));
        Assert.Equal(TimeSpan.FromMilliseconds(60), service.Duration(TimeSpan.FromMilliseconds(60), MotionKind.Opacity));
    }

    [Fact]
    public void Dispose_unsubscribes_from_windows()
    {
        var service = new ReducedMotionService(_system, ReducedMotionPreference.System);

        service.Dispose();

        Assert.Equal(0, _system.SubscriberCount);
    }

    [Fact]
    public void A_throwing_subscriber_does_not_stop_the_state_change()
    {
        using var service = new ReducedMotionService(_system, ReducedMotionPreference.System);
        service.Changed += (_, _) => throw new InvalidOperationException("bad subscriber");

        Assert.Throws<InvalidOperationException>(() => _system.Set(false));
        Assert.True(service.IsReduced);
    }

    private sealed class FakeAnimationSource : ISystemAnimationSource
    {
        private EventHandler? _changed;

        public bool AnimationsEnabled { get; set; }

        public int SubscriberCount => _changed?.GetInvocationList().Length ?? 0;

        public event EventHandler? Changed
        {
            add => _changed += value;
            remove => _changed -= value;
        }

        public void Set(bool enabled)
        {
            AnimationsEnabled = enabled;
            _changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
