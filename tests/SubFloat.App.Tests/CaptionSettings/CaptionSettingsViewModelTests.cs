using System.Globalization;
using System.IO;
using System.Xml.Linq;
using SubFloat.App.Features.CaptionPreferences;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.App.Tests.Design;
using SubFloat.App.Tests.Shell;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;
using CaptionSettingsModel = SubFloat.Core.Settings.CaptionSettings;

namespace SubFloat.App.Tests.CaptionPreferences;

public sealed class CaptionSettingsViewModelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class FakeFontCatalogProvider : IFontCatalogProvider
    {
        private static readonly CaptionFontEntry[] Fonts =
        [
            new CaptionFontEntry(CaptionSettingsModel.BundledFontFamily, IsBundledDefault: true, HasVerifiedVietnameseCoverage: true),
            new CaptionFontEntry(CaptionSettingsModel.BundledInterFontFamily, IsBundledDefault: true, HasVerifiedVietnameseCoverage: true),
            new CaptionFontEntry(CaptionSettingsModel.BundledNunitoSansFontFamily, IsBundledDefault: true, HasVerifiedVietnameseCoverage: true),
            new CaptionFontEntry("Segoe UI Variable", IsBundledDefault: false, HasVerifiedVietnameseCoverage: true),
            new CaptionFontEntry("Segoe UI", IsBundledDefault: false, HasVerifiedVietnameseCoverage: true),
            new CaptionFontEntry("Arial", IsBundledDefault: false, HasVerifiedVietnameseCoverage: false),
        ];

        public IReadOnlyList<CaptionFontEntry> GetAvailableFonts() => Fonts;

        public bool HasVerifiedVietnameseCoverage(string familyName) =>
            Fonts.Any(f => string.Equals(f.FamilyName, familyName, StringComparison.OrdinalIgnoreCase) && f.HasVerifiedVietnameseCoverage);
    }

    /// <summary>Holds a single <see cref="UpdateSettingsAsync"/> call open on a gate for race and disposal tests.</summary>
    private sealed class GatedShellController(FakeShellController inner) : IShellController
    {
        private readonly Lock _gateLock = new();
        private readonly TaskCompletionSource _writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _gate;
        private int _completedWrites;
        private int _targetWriteCount;
        private TaskCompletionSource? _writesReachedTarget;

        public Task WriteEntered => _writeEntered.Task;

        public TaskCompletionSource? Gate
        {
            get => _gate;
            set => _gate = value;
        }

        public int CompletedWrites
        {
            get
            {
                lock (_gateLock)
                {
                    return _completedWrites;
                }
            }
        }

        public event Action<AppState>? StateChanged
        {
            add => inner.StateChanged += value;
            remove => inner.StateChanged -= value;
        }

        public event Action<SettingsSnapshot>? SettingsChanged
        {
            add => inner.SettingsChanged += value;
            remove => inner.SettingsChanged -= value;
        }

        public event Action<CaptionPresenter?>? PresenterChanged
        {
            add => inner.PresenterChanged += value;
            remove => inner.PresenterChanged -= value;
        }

        public AppState State => inner.State;

        public AppSettings CurrentSettings => inner.CurrentSettings;

        public long SettingsVersion => inner.SettingsVersion;

        public CaptionPresenter? Presenter => inner.Presenter;

        public Task<AppSettings> GetSettingsAsync() => inner.GetSettingsAsync();

        public Task<SettingsSnapshot> GetSettingsSnapshotAsync() => inner.GetSettingsSnapshotAsync();

        public Task InitializeAsync() => inner.InitializeAsync();

        public Task StartAsync() => inner.StartAsync();

        public Task StopAsync() => inner.StopAsync();

        public Task PauseAsync() => inner.PauseAsync();

        public Task ResumeAsync() => inner.ResumeAsync();

        public Task TogglePauseAsync() => inner.TogglePauseAsync();

        public Task SetModeAsync(CaptionMode mode) => inner.SetModeAsync(mode);

        public Task SetLockedAsync(bool locked) => inner.SetLockedAsync(locked);

        public Task SetOverlayVisibleAsync(bool visible) => inner.SetOverlayVisibleAsync(visible);

        public Task<bool> ExecuteFixAsync(AppFixAction fix) => inner.ExecuteFixAsync(fix);

        public Task WaitForWriteCountAsync(int targetCount, CancellationToken ct)
        {
            TaskCompletionSource tcs;
            lock (_gateLock)
            {
                if (_completedWrites >= targetCount)
                {
                    return Task.CompletedTask;
                }

                _targetWriteCount = targetCount;
                _writesReachedTarget = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = _writesReachedTarget;
            }

            return tcs.Task.WaitAsync(Bound, ct);
        }

        public async Task UpdateSettingsAsync(Action<AppSettings> edit)
        {
            _writeEntered.TrySetResult();
            if (_gate is { } gate)
            {
                await gate.Task.ConfigureAwait(false);
            }

            await inner.UpdateSettingsAsync(edit).ConfigureAwait(false);
            TaskCompletionSource? notify = null;
            lock (_gateLock)
            {
                _completedWrites++;
                if (_writesReachedTarget is not null && _completedWrites >= _targetWriteCount)
                {
                    notify = _writesReachedTarget;
                    _writesReachedTarget = null;
                }
            }

            notify?.TrySetResult();
        }
    }

    [Fact]
    public async Task Settings_changes_persist_and_update_controller_and_preview_immediately()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();
        var fakeTime = new FakeTimerTimeProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), fakeTime);
        await vm.LoadAsync();

        Assert.Equal(CaptionMode.Dual, vm.Mode);
        Assert.Equal(CaptionSettingsModel.DefaultFontFamily, vm.FontFamily);
        Assert.Equal(28.0, vm.FontSize);
        Assert.Equal(0.72, vm.PlateOpacity, precision: 2);
        Assert.Equal(0.80, vm.MaxPlateOpacity, precision: 2);
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, vm.BackgroundMode);
        Assert.True(vm.Outline);
        Assert.True(vm.SubtleDropShadow);
        Assert.False(vm.ReducedMotion);
        Assert.Equal(6, vm.AutoHideSilenceSeconds);
        Assert.Equal(OverlayPreset.BottomCenter, vm.PositionPreset);

        await vm.SetModeAsync(CaptionMode.Translation);
        await vm.SetFontFamilyAsync("Segoe UI");
        await vm.SetFontSizeAsync(36.0);
        await vm.SetPlateOpacityAsync(0.80);
        await vm.SetOutlineAsync(false);
        await vm.SetPositionPresetAsync(OverlayPreset.TopRight);

        AppSettings saved = await controller.GetSettingsAsync();
        Assert.Equal(CaptionMode.Translation, saved.Captions.Mode);
        Assert.Equal("Segoe UI", saved.Captions.FontFamily);
        Assert.Equal(36.0, saved.Captions.FontSize);
        Assert.Equal(0.80, saved.Captions.PlateOpacity, precision: 2);
        Assert.False(saved.Captions.Outline);
        Assert.Equal(OverlayPreset.TopRight, saved.Overlay.Preset);

        // Controller state (which drives the live overlay) reflects the mode change immediately.
        Assert.Equal(CaptionMode.Translation, controller.State.Mode);

        // Preview render style reflects every change immediately.
        Assert.Equal(CaptionMode.Translation, vm.PreviewStyle.Mode);
        Assert.Equal("Segoe UI", vm.PreviewStyle.FontFamily);
        Assert.Equal(36.0, vm.PreviewStyle.TranslationFontSize);
        Assert.Equal(28.8, vm.PreviewStyle.SourceFontSize, precision: 1);
        Assert.Equal(0.80, vm.PreviewStyle.PlateOpacity, precision: 2);
        Assert.False(vm.PreviewStyle.EffectiveOutline);
    }

    [Theory]
    [InlineData(0.72, false, false, false)]
    [InlineData(0.70, false, false, false)]
    [InlineData(0.69, false, true, true)]
    [InlineData(0.50, false, true, true)]
    [InlineData(0.00, false, true, true)]
    [InlineData(0.50, true, true, true)]
    public async Task Plate_opacity_below_0_70_shows_forced_outline_note_and_forces_effective_outline(
        double plateOpacity,
        bool outlineSetting,
        bool expectedNoticeVisible,
        bool expectedEffectiveOutline)
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();
        var fakeTime = new FakeTimerTimeProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), fakeTime);
        await vm.LoadAsync();

        await vm.SetOutlineAsync(outlineSetting);
        await vm.SetPlateOpacityAsync(plateOpacity);

        Assert.Equal(expectedNoticeVisible, vm.IsForcedOutlineNoticeVisible);
        Assert.Equal(expectedEffectiveOutline, vm.EffectiveOutline);
        Assert.Equal(expectedEffectiveOutline, vm.PreviewStyle.EffectiveOutline);
        Assert.Equal(expectedNoticeVisible, vm.PreviewStyle.IsOutlineForced);

        if (expectedNoticeVisible)
        {
            Assert.False(string.IsNullOrWhiteSpace(vm.ForcedOutlineNoticeText));
        }
    }

    [Fact]
    public async Task Preview_uses_core_caption_presenter_and_matches_overlay_slot_contract()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();
        var fakeTime = new FakeTimerTimeProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), fakeTime);
        await vm.LoadAsync();

        // Dual mode reserves 2 source + 2 translation = 4 slots.
        Assert.Equal(CaptionMode.Dual, vm.PreviewSnapshot.Mode);
        Assert.Equal(2, vm.PreviewSnapshot.SourceLines.Length);
        Assert.Equal(2, vm.PreviewSnapshot.TranslationLines.Length);
        Assert.Equal(4, vm.PreviewSnapshot.TotalSlotCount);
        Assert.True(vm.PreviewSnapshot.HasVisibleText);

        // Source mode reserves 2 source + 0 translation = 2 slots.
        await vm.SetModeAsync(CaptionMode.Source);
        Assert.Equal(CaptionMode.Source, vm.PreviewSnapshot.Mode);
        Assert.Equal(2, vm.PreviewSnapshot.SourceLines.Length);
        Assert.Empty(vm.PreviewSnapshot.TranslationLines);
        Assert.Equal(2, vm.PreviewSnapshot.TotalSlotCount);

        // Translation mode reserves 0 source + 2 translation = 2 slots.
        await vm.SetModeAsync(CaptionMode.Translation);
        Assert.Equal(CaptionMode.Translation, vm.PreviewSnapshot.Mode);
        Assert.Empty(vm.PreviewSnapshot.SourceLines);
        Assert.Equal(2, vm.PreviewSnapshot.TranslationLines.Length);
        Assert.Equal(2, vm.PreviewSnapshot.TotalSlotCount);

        // Verify the view XAML hosts the shared CaptionPreviewRenderer control.
        string viewXamlPath = Path.Combine(DesignTestPaths.AppRoot, "Features", "CaptionSettings", "CaptionSettingsView.xaml");
        Assert.True(File.Exists(viewXamlPath), $"Expected CaptionSettingsView.xaml at {viewXamlPath}");
        XDocument doc = XDocument.Parse(File.ReadAllText(viewXamlPath));
        Assert.Contains(doc.Descendants(), e => e.Name.LocalName == "CaptionPreviewRenderer");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(33)]
    public async Task Slider_burst_coalesces_deterministically_to_one_write_with_zero_jump_backs(int tickMs)
    {
        var savedSnapshots = new List<AppSettings>();
        var settingsStore = new RecordingSettingsStore(savedSnapshots);
        var catalog = ModelCatalog.LoadDefault();
        await using var appController = new AppController(
            settingsStore,
            new StubModelInventory(),
            catalog,
            new UnusedTranscriberFactory(),
            new UnusedTranslatorFactory(),
            new UnusedAudioSourceFactory(),
            new UnusedPipelineFactory());
        using var adapter = new AppControllerAdapter(appController);
        await adapter.InitializeAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        int savesBefore = savedSnapshots.Count;

        var fakeTime = new FakeTimerTimeProvider();
        var dispatcher = new QueuedUiDispatcher();
        using var vm = new CaptionSettingsViewModel(adapter, new Localizer(), new FakeFontCatalogProvider(), dispatcher, fakeTime);
        dispatcher.Pump();
        Assert.Equal(0, fakeTime.ActiveTimerCount);

        var regressions = new List<(double User, double Shown)>();
        double lastUserValue = 0;
        for (double v = 30; v <= 64; v += 2)
        {
            vm.FontSize = v;
            lastUserValue = v;
            Assert.Equal(v, vm.PreviewStyle.TranslationFontSize);
            fakeTime.Advance(TimeSpan.FromMilliseconds(tickMs));
            dispatcher.Pump(() =>
            {
                if (vm.FontSize < lastUserValue)
                {
                    regressions.Add((lastUserValue, vm.FontSize));
                }
            });
        }

        // During the 18-tick burst (at 1 ms, 16 ms, or 33 ms Windows key/track repeat), 0 writes have fired yet.
        Assert.Equal(savesBefore, savedSnapshots.Count);
        Assert.Equal(1, fakeTime.ActiveTimerCount);

        // Advance fake time past the trailing debounce window: exactly 1 write fires.
        Assert.Equal(1, fakeTime.Advance(CaptionSettingsViewModel.DebounceWindow));
        SettingsSnapshot settled = await adapter.GetSettingsSnapshotAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        dispatcher.Pump(() =>
        {
            if (vm.FontSize < lastUserValue)
            {
                regressions.Add((lastUserValue, vm.FontSize));
            }
        });

        int saves = savedSnapshots.Count - savesBefore;
        Assert.Equal(1, saves);
        Assert.Equal(64.0, settled.Settings.Captions.FontSize);
        Assert.Equal(64.0, vm.FontSize);
        Assert.Empty(regressions);

        // Idle check (P10): timer is disarmed and advancing further time triggers 0 extra writes.
        Assert.Equal(0, fakeTime.ActiveTimerCount);
        Assert.Equal(0, fakeTime.Advance(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, savedSnapshots.Count - savesBefore);
    }

    [Fact]
    public void Slider_drag_session_and_key_up_commit_write_immediately_without_debounce_delay()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fakeTime = new FakeTimerTimeProvider();
        using var vm = new CaptionSettingsViewModel(controller, localizer, new FakeFontCatalogProvider(), new InlineUiDispatcher(), fakeTime);

        // Thumb drag: 0 writes during drag, 1 write on release.
        vm.BeginSliderDrag();
        for (double v = 30; v <= 64; v += 2)
        {
            vm.FontSize = v;
            Assert.Equal(v, vm.PreviewStyle.TranslationFontSize);
        }

        Assert.Equal(0, controller.UpdateSettingsCount);
        Assert.Equal(0, fakeTime.ActiveTimerCount);

        vm.EndSliderDrag();
        Assert.Equal(1, controller.UpdateSettingsCount);
        Assert.Equal(64.0, controller.CurrentSettings.Captions.FontSize);
        Assert.Equal(0, fakeTime.ActiveTimerCount);

        // Keyboard commit (KeyUp / LostKeyboardFocus): flushes debounced edit immediately.
        vm.FontSize = 42;
        Assert.Equal(1, controller.UpdateSettingsCount);
        Assert.Equal(1, fakeTime.ActiveTimerCount);

        vm.CommitPendingSliderEdit();
        Assert.Equal(2, controller.UpdateSettingsCount);
        Assert.Equal(42.0, controller.CurrentSettings.Captions.FontSize);
        Assert.Equal(0, fakeTime.ActiveTimerCount);
    }

    [Fact]
    public void Stale_settings_notification_never_overwrites_newer_local_value()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fakeTime = new FakeTimerTimeProvider();
        using var vm = new CaptionSettingsViewModel(controller, localizer, new FakeFontCatalogProvider(), new InlineUiDispatcher(), fakeTime);

        AppSettings stale = controller.CurrentSettings;
        stale.Captions.FontSize = 30;
        long staleVersion = controller.SettingsVersion;

        vm.FontSize = 40;
        // Stale snapshot while debouncing is ignored.
        controller.PublishSettingsSnapshot(staleVersion, stale);
        Assert.Equal(40.0, vm.FontSize);

        // Flush debounce and verify stale snapshot after flush is also ignored.
        fakeTime.Advance(CaptionSettingsViewModel.DebounceWindow);
        Assert.Equal(40.0, controller.CurrentSettings.Captions.FontSize);
        controller.PublishSettingsSnapshot(staleVersion, stale);

        Assert.Equal(40.0, controller.CurrentSettings.Captions.FontSize);
        Assert.Equal(40.0, vm.FontSize);
    }

    [Fact]
    public async Task External_change_during_in_flight_write_is_preserved_and_reconciled_when_idle()
    {
        var inner = new FakeShellController();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new GatedShellController(inner) { Gate = gate };
        var fakeTime = new FakeTimerTimeProvider();
        using var vm = new CaptionSettingsViewModel(controller, new Localizer(), new FakeFontCatalogProvider(), new InlineUiDispatcher(), fakeTime);
        Assert.Equal(CaptionMode.Dual, vm.Mode);

        // Trigger write #1 (FontSize = 40) and hold it in flight.
        vm.FontSize = 40;
        fakeTime.Advance(CaptionSettingsViewModel.DebounceWindow);
        await controller.WriteEntered.WaitAsync(Bound, TestContext.Current.CancellationToken);

        // Meanwhile another surface (tray / hotkey / Overview) changes Mode to Translation.
        await inner.SetModeAsync(CaptionMode.Translation);
        Assert.Equal(CaptionMode.Translation, inner.CurrentSettings.Captions.Mode);

        // Release write #1: dirty-field bitmask writes ONLY FontSize, preserving Mode = Translation,
        // and idle reconciliation updates vm.Mode to Translation before FlushPendingAsync completes.
        gate.SetResult();
        await vm.FlushPendingAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(40.0, inner.CurrentSettings.Captions.FontSize);
        Assert.Equal(CaptionMode.Translation, inner.CurrentSettings.Captions.Mode);
        Assert.Equal(CaptionMode.Translation, vm.Mode);
    }

    [Fact]
    public async Task Dispose_with_pending_or_in_flight_edit_persists_last_value()
    {
        // Case A: write #1 (40) is held in flight while newer edit (44) is pending, then Dispose runs.
        var innerA = new FakeShellController();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controllerA = new GatedShellController(innerA) { Gate = gate };
        var fakeTimeA = new FakeTimerTimeProvider();
        var vmA = new CaptionSettingsViewModel(controllerA, new Localizer(), new FakeFontCatalogProvider(), new InlineUiDispatcher(), fakeTimeA);

        vmA.FontSize = 40;
        fakeTimeA.Advance(CaptionSettingsViewModel.DebounceWindow);
        await controllerA.WriteEntered.WaitAsync(Bound, TestContext.Current.CancellationToken);

        vmA.FontSize = 44; // pending while write #1 is in flight
        vmA.Dispose();

        Task twoWritesDone = controllerA.WaitForWriteCountAsync(2, TestContext.Current.CancellationToken);
        gate.SetResult();
        await twoWritesDone;

        Assert.Equal(44.0, innerA.CurrentSettings.Captions.FontSize);

        // Case B: debounced edit (52) has not flushed yet when Dispose runs (user closes/hides immediately).
        var innerB = new FakeShellController();
        var fakeTimeB = new FakeTimerTimeProvider();
        var vmB = new CaptionSettingsViewModel(innerB, new Localizer(), new FakeFontCatalogProvider(), new InlineUiDispatcher(), fakeTimeB);

        vmB.FontSize = 52;
        Assert.Equal(0, innerB.UpdateSettingsCount);
        vmB.Dispose();

        Assert.Equal(1, innerB.UpdateSettingsCount);
        Assert.Equal(52.0, innerB.CurrentSettings.Captions.FontSize);
    }

    [Fact]
    public async Task Adapter_GetSettingsAsync_does_not_regress_monotonic_version_and_snapshot_pairs_version()
    {
        var savedSnapshots = new List<AppSettings>();
        var settingsStore = new RecordingSettingsStore(savedSnapshots);
        var catalog = ModelCatalog.LoadDefault();
        await using var appController = new AppController(
            settingsStore,
            new StubModelInventory(),
            catalog,
            new UnusedTranscriberFactory(),
            new UnusedTranslatorFactory(),
            new UnusedAudioSourceFactory(),
            new UnusedPipelineFactory());
        using var adapter = new AppControllerAdapter(appController);
        await adapter.InitializeAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        long vAfterInit = adapter.SettingsVersion;
        _ = await adapter.GetSettingsAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(vAfterInit, adapter.SettingsVersion);

        await adapter.UpdateSettingsAsync(s => s.Captions.FontSize = 34).WaitAsync(Bound, TestContext.Current.CancellationToken);
        long vAfterUpdate = adapter.SettingsVersion;
        Assert.True(vAfterUpdate > vAfterInit);

        SettingsSnapshot snap = await adapter.GetSettingsSnapshotAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(34.0, snap.Settings.Captions.FontSize);
        Assert.True(snap.Version > vAfterUpdate);
    }

    [Fact]
    public async Task Reset_defaults_restores_spec_caption_settings()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();
        var fakeTime = new FakeTimerTimeProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), fakeTime);
        await vm.LoadAsync();

        await vm.SetModeAsync(CaptionMode.Source);
        await vm.SetFontSizeAsync(48.0);
        await vm.SetPlateOpacityAsync(0.30);
        await vm.SetOutlineAsync(false);
        await vm.SetBackgroundModeAsync(OverlayBackgroundMode.None);
        await vm.SetSubtleDropShadowAsync(false);
        await vm.SetReducedMotionAsync(true);
        await vm.SetAutoHideSilenceSecondsAsync(15);
        await vm.SetPositionPresetAsync(OverlayPreset.TopLeft);

        await vm.ResetDefaultsAsync();

        Assert.Equal(CaptionMode.Dual, vm.Mode);
        Assert.Equal(CaptionSettingsModel.DefaultFontFamily, vm.FontFamily);
        Assert.Equal(28.0, vm.FontSize);
        Assert.Equal(0.72, vm.PlateOpacity, precision: 2);
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, vm.BackgroundMode);
        Assert.True(vm.Outline);
        Assert.True(vm.SubtleDropShadow);
        Assert.False(vm.ReducedMotion);
        Assert.Equal(6, vm.AutoHideSilenceSeconds);
        Assert.False(vm.IsForcedOutlineNoticeVisible);
        Assert.Equal(OverlayPreset.BottomCenter, vm.PositionPreset);
    }

    [Fact]
    public async Task Background_modes_reduced_motion_and_auto_hide_update_preview_and_persist()
    {
        var localizer = new Localizer();
        var fonts = new FakeFontCatalogProvider();
        var fakeTime = new FakeTimerTimeProvider();

        var initial = new AppSettings();
        initial.Captions.VisualStyle = CaptionVisualStyle.Custom;
        var controller = new FakeShellController(initial);
        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), fakeTime);
        await vm.LoadAsync();

        Assert.Equal(CaptionVisualStyle.Custom, vm.VisualStyle);
        Assert.Equal(3, vm.BackgroundModeChoices.Count);
        Assert.True(vm.IsPlateOpacityAdjustable);

        // Mode 1: None forces outline + drop shadow on and hides plate opacity slider adjustment.
        await vm.SetOutlineAsync(false);
        await vm.SetSubtleDropShadowAsync(false);
        await vm.SetBackgroundModeAsync(OverlayBackgroundMode.None);
        Assert.Equal(OverlayBackgroundMode.None, vm.BackgroundMode);
        Assert.False(vm.IsPlateOpacityAdjustable);
        Assert.True(vm.IsBackgroundNoneNoticeVisible);
        Assert.False(vm.IsFrostedHintVisible);
        Assert.True(vm.EffectiveOutline);
        Assert.True(vm.EffectiveDropShadow);
        Assert.Equal(0.0, vm.PreviewStyle.EffectivePlateOpacity, precision: 2);
        Assert.True(vm.PreviewStyle.EffectiveOutline);
        Assert.True(vm.PreviewStyle.EffectiveDropShadow);

        // Mode 2: FrostedGlass uses frosted visual backdrop and shows frosted hint.
        await vm.SetBackgroundModeAsync(OverlayBackgroundMode.FrostedGlass);
        Assert.Equal(OverlayBackgroundMode.FrostedGlass, vm.BackgroundMode);
        Assert.False(vm.IsPlateOpacityAdjustable);
        Assert.False(vm.IsBackgroundNoneNoticeVisible);
        Assert.True(vm.IsFrostedHintVisible);
        Assert.Equal(1.0, vm.PreviewStyle.EffectivePlateOpacity, precision: 2);

        // Mode 3: TranslucentDark clamps opacity to 0.00-0.80.
        await vm.SetBackgroundModeAsync(OverlayBackgroundMode.TranslucentDark);
        await vm.SetPlateOpacityAsync(0.95);
        Assert.True(vm.IsPlateOpacityAdjustable);
        Assert.Equal(0.80, vm.PlateOpacity, precision: 2);
        Assert.Equal(0.80, vm.PreviewStyle.EffectivePlateOpacity, precision: 2);

        // Reduced motion & auto-hide silence persist cleanly.
        await vm.SetReducedMotionAsync(true);
        await vm.SetAutoHideSilenceSecondsAsync(10);

        AppSettings saved = await controller.GetSettingsAsync();
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, saved.Captions.BackgroundMode);
        Assert.Equal(0.80, saved.Captions.PlateOpacity, precision: 2);
        Assert.True(saved.Captions.ReducedMotion);
        Assert.Equal(10, saved.Captions.AutoHideSilenceSeconds);
        Assert.True(vm.PreviewStyle.ReducedMotion);
        Assert.Equal(10, vm.PreviewStyle.AutoHideSilenceSeconds);

        // Localization updates background mode and auto-hide labels cleanly in EN & VI.
        localizer.SetCulture("vi");
        Assert.Equal("Không nền (viền chữ)", vm.BackgroundModeChoices[0].Label);
        Assert.Equal("Kính mờ", vm.BackgroundModeChoices[1].Label);
        Assert.Equal("Nền tối mờ", vm.BackgroundModeChoices[2].Label);
        Assert.Equal("Giảm hiệu ứng", vm.ReducedMotionLabel);
    }

    [Fact]
    public async Task Custom_position_preset_sets_notice_until_user_picks_a_named_preset()
    {
        var initial = new AppSettings();
        initial.Overlay.Preset = OverlayPreset.Custom;
        var localizer = new Localizer();
        var controller = new FakeShellController(initial);
        var fonts = new FakeFontCatalogProvider();
        var fakeTime = new FakeTimerTimeProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), fakeTime);
        await vm.LoadAsync();

        Assert.True(vm.IsCustomPresetActive);
        Assert.Equal(7, vm.PositionPresets.Count);

        await vm.SetPositionPresetAsync(OverlayPreset.Center);
        Assert.False(vm.IsCustomPresetActive);
        Assert.Equal(OverlayPreset.Center, vm.PositionPreset);
    }

    [Fact]
    public void Render_style_scales_source_font_and_outline_thickness_per_spec()
    {
        var settings = new CaptionSettingsModel
        {
            VisualStyle = CaptionVisualStyle.Custom,
            Mode = CaptionMode.Dual,
            FontFamily = "Be Vietnam Pro",
            FontSize = 28,
            PlateOpacity = 0.72,
            Outline = true,
            MaxLines = 2,
        };

        CaptionRenderStyle style = CaptionRenderStyle.FromSettings(settings);
        Assert.Equal(28.0, style.TranslationFontSize);
        Assert.Equal(22.4, style.SourceFontSize, precision: 1);
        Assert.Equal(1.25, style.OutlineThickness, precision: 2);
        Assert.Equal(0.75, style.UnstableTailOpacity, precision: 2);
        Assert.True(style.EffectiveOutline);
        Assert.False(style.IsOutlineForced);

        settings.FontSize = 56;
        settings.PlateOpacity = 0.40;
        settings.Outline = false;
        CaptionRenderStyle large = CaptionRenderStyle.FromSettings(settings);
        Assert.Equal(56.0, large.TranslationFontSize);
        Assert.Equal(44.8, large.SourceFontSize, precision: 1);
        Assert.Equal(2.50, large.OutlineThickness, precision: 2);
        Assert.True(large.EffectiveOutline);
        Assert.True(large.IsOutlineForced);
    }

    [Fact]
    public async Task Out_of_order_culture_updates_are_ignored_and_dispose_unsubscribes()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();
        var fakeTime = new FakeTimerTimeProvider();

        var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), fakeTime);
        await vm.LoadAsync();

        localizer.SetCulture("en"); // version 1
        Assert.Equal("Captions", vm.PageHeading);

        localizer.SetCulture("vi"); // version 2
        Assert.Equal("Phụ đề", vm.PageHeading);

        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 1));
        Assert.Equal("Phụ đề", vm.PageHeading);

        vm.Dispose();
        await controller.UpdateSettingsAsync(s => s.Captions.FontSize = 44);
        Assert.Equal(28.0, vm.FontSize);
    }

    [Fact]
    public async Task Real_app_controller_adapter_persists_caption_changes_and_updates_state()
    {
        var savedSnapshots = new List<AppSettings>();
        var settingsStore = new RecordingSettingsStore(savedSnapshots);
        var catalog = ModelCatalog.LoadDefault();
        await using var appController = new AppController(
            settingsStore,
            new StubModelInventory(),
            catalog,
            new UnusedTranscriberFactory(),
            new UnusedTranslatorFactory(),
            new UnusedAudioSourceFactory(),
            new UnusedPipelineFactory());
        using var adapter = new AppControllerAdapter(appController);
        await adapter.InitializeAsync();

        var localizer = new Localizer();
        var fonts = new FakeFontCatalogProvider();
        using var vm = new CaptionSettingsViewModel(adapter, localizer, fonts, new InlineUiDispatcher(), new FakeTimerTimeProvider());
        await vm.LoadAsync();

        await vm.SetModeAsync(CaptionMode.Source);
        await vm.SetPlateOpacityAsync(0.65);

        Assert.NotEmpty(savedSnapshots);
        AppSettings lastSaved = savedSnapshots[^1];
        Assert.Equal(CaptionMode.Source, lastSaved.Captions.Mode);
        Assert.Equal(0.65, lastSaved.Captions.PlateOpacity, precision: 2);
        Assert.Equal(CaptionMode.Source, appController.State.Mode);
        Assert.True(vm.IsForcedOutlineNoticeVisible);
    }

    [Fact]
    public async Task Visual_style_presets_persist_update_preview_and_preserve_font_choice()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();
        var fakeTime = new FakeTimerTimeProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), fakeTime);
        await vm.LoadAsync();

        Assert.Equal(CaptionVisualStyle.Minimal, vm.VisualStyle);
        Assert.Equal(CaptionSettingsModel.BundledFontFamily, vm.FontFamily);
        Assert.Equal(1, vm.AvailableFonts.Count(f => string.Equals(f.FamilyName, CaptionSettingsModel.BundledFontFamily, StringComparison.Ordinal)));
        Assert.Contains(vm.AvailableFonts, f => f.FamilyName == CaptionSettingsModel.BundledInterFontFamily);
        Assert.Contains(vm.AvailableFonts, f => f.FamilyName == CaptionSettingsModel.BundledNunitoSansFontFamily);
        Assert.Contains(vm.AvailableFonts, f => f.FamilyName == "Segoe UI Variable");
        Assert.Contains(vm.AvailableFonts, f => f.FamilyName == "Segoe UI");
        Assert.Equal(4, vm.VisualStyleChoices.Count);
        Assert.False(string.IsNullOrWhiteSpace(vm.VisualStyleLabel));
        Assert.False(string.IsNullOrWhiteSpace(vm.VisualStyleHint));

        // Variant A: Minimal
        await vm.SetVisualStyleAsync(CaptionVisualStyle.Minimal);
        Assert.Equal(CaptionVisualStyle.Minimal, vm.VisualStyle);
        Assert.Equal(OverlayBackgroundMode.None, vm.BackgroundMode);
        Assert.False(vm.IsPlateOpacityAdjustable);
        Assert.True(vm.EffectiveOutline);
        Assert.True(vm.EffectiveDropShadow);
        Assert.Equal(CaptionVisualStyle.Minimal, vm.PreviewStyle.VisualStyle);
        Assert.Equal(0.0, vm.PreviewStyle.EffectivePlateOpacity);

        // Changing font choice keeps the selected Variant intact.
        await vm.SetFontFamilyAsync("Inter");
        Assert.Equal(CaptionVisualStyle.Minimal, vm.VisualStyle);
        Assert.Equal("Inter", vm.FontFamily);
        Assert.Equal("Inter", vm.PreviewStyle.FontFamily);

        // Variant B: Frosted Glass Pro
        await vm.SetVisualStyleAsync(CaptionVisualStyle.FrostedGlassPro);
        Assert.Equal(CaptionVisualStyle.FrostedGlassPro, vm.VisualStyle);
        Assert.Equal(OverlayBackgroundMode.FrostedGlass, vm.BackgroundMode);
        Assert.False(vm.IsPlateOpacityAdjustable);
        Assert.Equal(1.0, vm.PreviewStyle.EffectivePlateOpacity);
        Assert.False(vm.PreviewStyle.UsesBoldTranslationWeight);

        // Variant C: Cinematic
        await vm.SetVisualStyleAsync(CaptionVisualStyle.Cinematic);
        Assert.Equal(CaptionVisualStyle.Cinematic, vm.VisualStyle);
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, vm.BackgroundMode);
        Assert.False(vm.IsPlateOpacityAdjustable);
        Assert.True(vm.PreviewStyle.UsesBoldTranslationWeight);
        Assert.Equal(1.0, vm.PreviewStyle.EffectivePlateOpacity);

        AppSettings saved = await controller.GetSettingsAsync();
        Assert.Equal(CaptionVisualStyle.Cinematic, saved.Captions.VisualStyle);
        Assert.Equal("Inter", saved.Captions.FontFamily);

        // Switching to a manual background mode returns VisualStyle to Custom cleanly.
        await vm.SetBackgroundModeAsync(OverlayBackgroundMode.TranslucentDark);
        Assert.Equal(CaptionVisualStyle.Custom, vm.VisualStyle);
        Assert.True(vm.IsPlateOpacityAdjustable);

        // Culture switch updates localized visual style labels.
        string viLabel = vm.VisualStyleChoices[2].Label;
        localizer.SetCulture("en");
        Assert.NotEqual(viLabel, vm.VisualStyleChoices[2].Label);
    }

    private sealed class RecordingSettingsStore(List<AppSettings> saved) : IControllerSettings
    {
        private readonly Lock _gate = new();

        public AppSettings Load() => new();

        public void Save(AppSettings settings)
        {
            AppSettings copy = SettingsJson.Deserialize(SettingsJson.Serialize(settings));
            lock (_gate)
            {
                saved.Add(copy);
            }
        }
    }

    private sealed class StubModelInventory : IModelInventory
    {
        public ModelReadiness GetReadiness(string modelId) => ModelReadiness.Ready;

        public Task DownloadAsync(string modelId, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public void Delete(string modelId)
        {
        }
    }

    private sealed class UnusedTranscriberFactory : ITranscriberFactory
    {
        public Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings compute, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedTranslatorFactory : ITranslatorFactory
    {
        public Task<LoadedTranslator> LoadAsync(TranslatorKind kind, AppSettings settings, string? sourceLanguage, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedAudioSourceFactory : IAudioSourceFactory
    {
        public Core.Audio.IAudioSource Create(AudioSettings audio) => throw new NotSupportedException();

        public AppIssueCode Classify(Exception failure) => AppIssueCode.AudioDeviceLost;
    }

    private sealed class UnusedPipelineFactory : ICaptionPipelineFactory
    {
        public ICaptionPipeline Create(
            Core.Transcription.ITranscriber transcriber,
            Core.Pipeline.CaptionPipelineOptions options,
            Core.Translation.Primitives.ITranslator? localTranslator,
            Core.Translation.Primitives.ITranslator? remoteTranslator,
            HistorySettings history) => throw new NotSupportedException();
    }
}
