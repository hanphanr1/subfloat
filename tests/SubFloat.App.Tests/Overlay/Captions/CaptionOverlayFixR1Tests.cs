using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>Regression tests for review r1: app-level translation badge, startup settings precedence, detach reset.</summary>
public sealed class CaptionOverlayFixR1Tests
{
    private static readonly AppIssue TranslationMissing = AppIssue.For(AppIssueCode.TranslationModelMissing, "opus-mt-en-vi");

    [Theory]
    [InlineData(AppStatus.Loading, CaptionPillKind.LoadingModel)]
    [InlineData(AppStatus.Paused, CaptionPillKind.Paused)]
    [InlineData(AppStatus.Error, CaptionPillKind.Error)]
    [InlineData(AppStatus.Listening, CaptionPillKind.None)]
    [InlineData(AppStatus.Silence, CaptionPillKind.None)]
    [InlineData(AppStatus.Slow, CaptionPillKind.None)]
    [InlineData(AppStatus.Off, CaptionPillKind.None)]
    public void App_status_maps_to_the_overlay_pill(AppStatus status, CaptionPillKind expected) =>
        Assert.Equal(expected, CaptionAppStatusMap.From(State(status, translationIssue: null)).Pill);

    [Fact]
    public void A_controller_translation_issue_maps_to_translation_unavailable()
    {
        Assert.True(CaptionAppStatusMap.From(State(AppStatus.Silence, TranslationMissing)).TranslationUnavailable);
        Assert.False(CaptionAppStatusMap.From(State(AppStatus.Silence, null)).TranslationUnavailable);
    }

    [Fact]
    public void A_controller_translation_issue_shows_the_badge_while_a_presenter_runs()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());
        vm.AttachPresenter();
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, source: ["only source"]));
        Assert.False(vm.IsBadgeVisible);

        CaptionChanges changes = vm.SetAppTranslationIssue(true);

        Assert.True(changes.HasFlag(CaptionChanges.Badge));
        Assert.True(vm.IsBadgeVisible);
        Assert.Equal(CaptionMotionKind.PillShow, vm.BadgeMotion);
        Assert.Equal("Chỉ phụ đề gốc", vm.BadgeText);

        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(1, CaptionMode.Dual, source: ["more source"]));
        Assert.True(vm.IsBadgeVisible, "a snapshot without a presenter-level issue keeps the app-level badge");

        vm.SetAppTranslationIssue(false);
        Assert.False(vm.IsBadgeVisible);
        Assert.Equal(CaptionMotionKind.PillHide, vm.BadgeMotion);
    }

    [Fact]
    public void The_badge_is_suppressed_in_source_mode_for_both_sources_of_the_issue()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());
        vm.AttachPresenter();
        vm.SetAppTranslationIssue(true);
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(
            0, CaptionMode.Source, source: ["src"], pill: new CaptionPillState(CaptionPillKind.TranslationUnavailable, true, "Timeout")));

        Assert.False(vm.IsBadgeVisible);

        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(1, CaptionMode.Dual, source: ["src"], sourceTransition: CaptionTrackTransition.ModeChanged));
        Assert.True(vm.IsBadgeVisible);
        Assert.Equal(CaptionMotionKind.None, vm.BadgeMotion);
    }

    [Fact]
    public void The_badge_needs_running_captions()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());

        vm.SetAppTranslationIssue(true);
        Assert.False(vm.IsBadgeVisible);

        vm.AttachPresenter();
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, visible: false));
        Assert.False(vm.IsBadgeVisible);

        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(1, CaptionMode.Dual));
        Assert.True(vm.IsBadgeVisible);

        vm.DetachPresenter(CaptionMode.Dual);
        Assert.False(vm.IsBadgeVisible);
    }

    [Fact]
    public void Startup_settings_do_not_overwrite_settings_applied_earlier()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());
        vm.ApplySettings(new CaptionSettings { FontSize = 40, PlateOpacity = 0.78 });

        Assert.Equal(CaptionChanges.None, vm.ApplyStartupSettings(new CaptionSettings { FontSize = 28, PlateOpacity = 0.72 }));
        Assert.Equal(40, vm.FontSize);
        Assert.Equal(0.78, vm.PlateOpacity);
    }

    [Fact]
    public void Startup_settings_apply_when_nothing_newer_arrived()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());

        Assert.NotEqual(CaptionChanges.None, vm.ApplyStartupSettings(new CaptionSettings { FontSize = 36, Mode = CaptionMode.Source }));
        Assert.Equal(36, vm.FontSize);
        Assert.Equal(CaptionMode.Source, vm.Mode);
    }

    [Fact]
    public void Settings_apply_the_mode_only_while_no_presenter_drives_it()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());
        CaptionChanges changes = vm.ApplySettings(new CaptionSettings { Mode = CaptionMode.Translation });
        Assert.True(changes.HasFlag(CaptionChanges.Layout));
        Assert.Equal(CaptionMode.Translation, vm.Mode);
        Assert.Equal((0, 2), (vm.Block.SourceSlots, vm.Block.TranslationSlots));

        vm.AttachPresenter();
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual));
        vm.ApplySettings(new CaptionSettings { Mode = CaptionMode.Source });
        Assert.Equal(CaptionMode.Dual, vm.Mode);
    }

    [Fact]
    public void Detaching_always_resets_the_line_slots_even_after_they_expired()
    {
        var vm = new CaptionOverlayViewModel(new Localizer());
        vm.AttachPresenter();
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, source: ["bye"], sourceTransition: CaptionTrackTransition.LineAdded));
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(1, CaptionMode.Dual, sourceTransition: CaptionTrackTransition.Expired));
        Assert.Equal(CaptionMotionKind.Expire, vm.SourceMotion(0));

        CaptionChanges changes = vm.DetachPresenter(CaptionMode.Dual);

        Assert.True(changes.HasFlag(CaptionChanges.Lines));
        Assert.True(vm.LinesReset);

        vm.AttachPresenter();
        vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, source: ["hello again"]));
        Assert.False(vm.LinesReset);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public void Outline_rule_reads_a_non_finite_plate_opacity_as_the_default_plate(double plate)
    {
        bool atDefault = CaptionMetrics.IsOutlineDrawn(false, CaptionMetrics.DefaultPlateOpacity);

        Assert.Equal(atDefault, CaptionMetrics.IsOutlineDrawn(false, plate));
        Assert.True(CaptionMetrics.IsOutlineDrawn(true, plate));
    }

    private static AppState State(AppStatus status, AppIssue? translationIssue) =>
        new(1, status, null, translationIssue, null, CaptionMode.Dual, OverlayVisible: true, OverlayLocked: true);
}
