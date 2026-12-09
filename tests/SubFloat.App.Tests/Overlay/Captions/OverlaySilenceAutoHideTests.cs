using SubFloat.App.Features.Overlay.Captions;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>
/// Deterministic fake-time tests for <see cref="OverlaySilenceAutoHide"/>: exact plate-hide and caption-fade
/// thresholds, reset on speech before threshold, off mode (0 s), and zero active timers when hidden or disposed.
/// </summary>
public sealed class OverlaySilenceAutoHideTests
{
    [Fact]
    public void Silence_hides_plate_first_then_fades_captions_out_at_exact_threshold_and_disarms_timer()
    {
        var clock = new CaptionTestClock();
        List<SilenceAutoHideStage> stages = [];
        OverlaySilenceAutoHide? autoHide = null;
        autoHide = new OverlaySilenceAutoHide(clock, () => stages.Add(autoHide!.Stage));
        try
        {
            autoHide.Configure(6);
            autoHide.NotifyActivity(hasVisibleCaptions: true);
            Assert.Equal(SilenceAutoHideStage.Active, autoHide.Stage);
            Assert.Equal(1, clock.ActiveTimers);

            TimeSpan plateDelay = OverlaySilenceAutoHide.PlateHideDelay(6);
            TimeSpan remainder = OverlaySilenceAutoHide.CaptionsFadeRemainder(6);
            Assert.Equal(TimeSpan.FromSeconds(6), plateDelay + remainder);

            // Just before plate-hide threshold: still active.
            clock.Advance(plateDelay - TimeSpan.FromMilliseconds(1));
            Assert.Equal(SilenceAutoHideStage.Active, autoHide.Stage);
            Assert.Empty(stages);

            // At exact plate-hide threshold: background plate hides first.
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(SilenceAutoHideStage.PlateHidden, autoHide.Stage);
            Assert.Equal([SilenceAutoHideStage.PlateHidden], stages);
            Assert.Equal(1, clock.ActiveTimers);

            // Just before full silence threshold: still PlateHidden.
            clock.Advance(remainder - TimeSpan.FromMilliseconds(1));
            Assert.Equal(SilenceAutoHideStage.PlateHidden, autoHide.Stage);

            // At exact 6 s silence threshold: captions fade out and timer is disarmed (0 active timers -> 0% idle CPU).
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(SilenceAutoHideStage.Hidden, autoHide.Stage);
            Assert.Equal([SilenceAutoHideStage.PlateHidden, SilenceAutoHideStage.Hidden], stages);
            Assert.Equal(0, clock.ActiveTimers);
        }
        finally
        {
            autoHide.Dispose();
        }

        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public void Speech_before_threshold_resets_timer_without_hiding_and_speech_after_hide_wakes_immediately()
    {
        var clock = new CaptionTestClock();
        int callbacks = 0;
        using var autoHide = new OverlaySilenceAutoHide(clock, () => callbacks++);
        autoHide.Configure(6);

        autoHide.NotifyActivity(hasVisibleCaptions: true);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(SilenceAutoHideStage.Active, autoHide.Stage);

        // New speech arrives before plate hides: resets countdown without changing stage.
        Assert.False(autoHide.NotifyActivity(hasVisibleCaptions: true));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(SilenceAutoHideStage.Active, autoHide.Stage);
        Assert.Equal(0, callbacks);

        // Let full 6 s elapse -> Hidden.
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(SilenceAutoHideStage.Hidden, autoHide.Stage);
        Assert.Equal(0, clock.ActiveTimers);

        // New speech wakes immediately back to Active and re-arms timer.
        Assert.True(autoHide.NotifyActivity(hasVisibleCaptions: true));
        Assert.Equal(SilenceAutoHideStage.Active, autoHide.Stage);
        Assert.Equal(1, clock.ActiveTimers);
    }

    [Fact]
    public void Auto_hide_zero_disables_timer_completely_and_wakes_if_hidden()
    {
        var clock = new CaptionTestClock();
        int callbacks = 0;
        using var autoHide = new OverlaySilenceAutoHide(clock, () => callbacks++);

        autoHide.Configure(SettingsLimits.AutoHideSilenceOff);
        autoHide.NotifyActivity(hasVisibleCaptions: true);
        Assert.Equal(0, clock.ActiveTimers);

        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(SilenceAutoHideStage.Active, autoHide.Stage);
        Assert.Equal(0, callbacks);

        // Enable, let hide, then disable -> wakes immediately with 0 timers.
        autoHide.Configure(4);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(SilenceAutoHideStage.Hidden, autoHide.Stage);

        Assert.True(autoHide.Configure(0));
        Assert.Equal(SilenceAutoHideStage.Active, autoHide.Stage);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public void Reset_and_dispose_disarm_timer_cleanly_and_never_fire_after_dispose()
    {
        var clock = new CaptionTestClock();
        int callbacks = 0;
        var autoHide = new OverlaySilenceAutoHide(clock, () => callbacks++);
        autoHide.Configure(4);
        autoHide.NotifyActivity(hasVisibleCaptions: true);
        Assert.Equal(1, clock.ActiveTimers);

        autoHide.Reset();
        Assert.Equal(0, clock.ActiveTimers);
        Assert.Equal(SilenceAutoHideStage.Active, autoHide.Stage);

        autoHide.NotifyActivity(hasVisibleCaptions: true);
        Assert.Equal(1, clock.ActiveTimers);
        autoHide.Dispose();
        Assert.Equal(0, clock.ActiveTimers);

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, callbacks);
    }
}
