using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.HotkeyPreferences;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.AudioPreferences;
using SubFloat.App.Tests.Design;
using SubFloat.App.Tests.Shell;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;
using HotkeySettingsModel = SubFloat.Core.Settings.HotkeySettings;

namespace SubFloat.App.Tests.HotkeyPreferences;

public sealed class HotkeySettingsViewModelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class TestHotkeyBackend : IHotkeyBackend
    {
        private readonly Dictionary<int, (uint Modifiers, uint Vk)> _active = [];
        private readonly Dictionary<(uint Modifiers, uint Vk), int> _blocked = [];

        public event Action<int>? HotkeyPressed;

        public int ActiveCount => _active.Count;

        public void BlockGesture(HotkeyGesture gesture, int win32Error = HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered)
        {
            Assert.True(VirtualKeyMapper.TryToVirtualKey(gesture.Key, out uint vk));
            uint mods = VirtualKeyMapper.ToWin32Modifiers(gesture.Modifiers);
            _blocked[(mods, vk)] = win32Error;
        }

        public void UnblockAll() => _blocked.Clear();

        public T InvokeOnOwner<T>(Func<T> action) => action();

        public bool TryRegister(int id, uint win32Modifiers, uint virtualKey, out int win32Error)
        {
            if (_blocked.TryGetValue((win32Modifiers, virtualKey), out int error))
            {
                win32Error = error;
                return false;
            }

            _active[id] = (win32Modifiers, virtualKey);
            win32Error = 0;
            return true;
        }

        public bool Unregister(int id) => _active.Remove(id);

        public void SimulatePress(int id) => HotkeyPressed?.Invoke(id);

        public void Dispose() => _active.Clear();
    }

    private static (
        HotkeySettingsViewModel ViewModel,
        FakeShellController Controller,
        GlobalHotkeyService HotkeyService,
        TestHotkeyBackend Backend,
        Localizer Localizer) CreateFixture(
        AppSettings? initialSettings = null,
        IUiDispatcher? dispatcher = null,
        string culture = "en",
        Action<TestHotkeyBackend>? configureBackend = null)
    {
        AppSettings seed = initialSettings ?? new AppSettings();
        var controller = new FakeShellController(seed);
        var backend = new TestHotkeyBackend();
        configureBackend?.Invoke(backend);
        var service = new GlobalHotkeyService(backend, ownsBackend: true);
        service.ApplySettings(seed.Hotkeys);

        var localizer = new Localizer();
        localizer.SetCulture(culture);

        var vm = new HotkeySettingsViewModel(
            controller,
            service,
            localizer,
            dispatcher ?? new InlineUiDispatcher());

        return (vm, controller, service, backend, localizer);
    }

    [Fact]
    public void Initial_state_lists_four_canonical_actions_with_defaults_active()
    {
        var (vm, _, service, _, _) = CreateFixture();
        using (service)
        using (vm)
        {
            Assert.Equal(4, vm.Rows.Count);
            Assert.Equal(
                [HotkeyAction.ShowHideCaptions, HotkeyAction.ToggleLock, HotkeyAction.CycleMode, HotkeyAction.PauseResume],
                vm.Rows.Select(r => r.Action).ToArray());

            Assert.False(vm.HasAnyConflict);
            Assert.False(vm.CanRestoreDefaults);
            Assert.All(vm.Rows, row =>
            {
                Assert.True(row.IsRequestedActive);
                Assert.False(row.HasConflict);
                Assert.False(row.HasRestoredGesture);
                Assert.Equal(row.DefaultGesture.ToString(), row.GestureDisplay);
            });
        }
    }

    [Fact]
    public async Task Capture_records_valid_gesture_persists_settings_and_rebinds_immediately()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (vm, controller, service, _, _) = CreateFixture();
        using (service)
        using (vm)
        {
            vm.BeginCapture(HotkeyAction.CycleMode);
            HotkeyRowViewModel row = vm.GetRow(HotkeyAction.CycleMode);
            Assert.True(row.IsRecording);

            HotkeyAssignOutcome outcome = await vm.HandleCapturedKeyAsync(
                HotkeyAction.CycleMode,
                HotkeyModifiers.Control | HotkeyModifiers.Shift,
                HotkeyKey.K,
                isModifierKey: false).WaitAsync(Bound, ct);

            Assert.Equal(HotkeyAssignOutcome.Assigned, outcome);
            Assert.False(row.IsRecording);
            Assert.Equal("Ctrl+Shift+K", row.GestureDisplay);
            Assert.True(row.IsRequestedActive);
            Assert.False(row.HasConflict);
            Assert.Equal("Ctrl+Shift+K", controller.CurrentSettings.Hotkeys.CycleMode);
            Assert.Equal(HotkeyGesture.Parse("Ctrl+Shift+K"), service.Snapshot.GetEntry(HotkeyAction.CycleMode).Gesture);
            Assert.Equal(HotkeyRegistrationStatus.Registered, service.Snapshot.GetEntry(HotkeyAction.CycleMode).Status);
            Assert.True(vm.CanRestoreDefaults);
        }
    }

    [Fact]
    public async Task Capture_rejects_duplicate_without_modifying_settings_or_dropping_working_shortcut()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (vm, controller, service, _, localizer) = CreateFixture();
        using (service)
        using (vm)
        {
            int writesBefore = controller.UpdateSettingsCount;

            vm.BeginCapture(HotkeyAction.ToggleLock);
            HotkeyAssignOutcome outcome = await vm.HandleCapturedKeyAsync(
                HotkeyAction.ToggleLock,
                HotkeyModifiers.Control | HotkeyModifiers.Alt,
                HotkeyKey.C, // Already bound to ShowHideCaptions
                isModifierKey: false).WaitAsync(Bound, ct);

            HotkeyRowViewModel row = vm.GetRow(HotkeyAction.ToggleLock);
            Assert.Equal(HotkeyAssignOutcome.RejectedDuplicate, outcome);
            Assert.Equal(writesBefore, controller.UpdateSettingsCount);
            Assert.Equal("Ctrl+Alt+L", controller.CurrentSettings.Hotkeys.ToggleLock);
            Assert.Equal(HotkeyDefaults.ToggleLock, service.Snapshot.GetEntry(HotkeyAction.ToggleLock).Gesture);
            Assert.Equal(HotkeyRegistrationStatus.Registered, service.Snapshot.GetEntry(HotkeyAction.ToggleLock).Status);

            Assert.True(row.HasConflict);
            Assert.Contains("Ctrl+Alt+C", row.ConflictMessage, StringComparison.Ordinal);
            Assert.Contains(localizer[HotkeySettingsViewModel.ResourceArea, "Action_ShowHideCaptions_Name"], row.ConflictMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Capture_rejects_reserved_and_unmodified_keys_with_localized_feedback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (vm, controller, service, _, _) = CreateFixture(culture: "vi");
        using (service)
        using (vm)
        {
            vm.BeginCapture(HotkeyAction.PauseResume);
            HotkeyAssignOutcome reserved = await vm.HandleCapturedKeyAsync(
                HotkeyAction.PauseResume,
                HotkeyModifiers.Alt,
                HotkeyKey.F4,
                isModifierKey: false).WaitAsync(Bound, ct);

            HotkeyRowViewModel row = vm.GetRow(HotkeyAction.PauseResume);
            Assert.Equal(HotkeyAssignOutcome.RejectedInvalid, reserved);
            Assert.True(row.HasConflict);
            Assert.Contains("Alt+F4", row.ConflictMessage, StringComparison.Ordinal);
            Assert.Equal("Ctrl+Alt+P", controller.CurrentSettings.Hotkeys.PauseResume);

            vm.BeginCapture(HotkeyAction.PauseResume);
            HotkeyAssignOutcome noMod = await vm.HandleCapturedKeyAsync(
                HotkeyAction.PauseResume,
                HotkeyModifiers.None,
                HotkeyKey.P,
                isModifierKey: false).WaitAsync(Bound, ct);

            Assert.Equal(HotkeyAssignOutcome.RejectedInvalid, noMod);
            Assert.True(row.HasConflict);
            Assert.False(string.IsNullOrWhiteSpace(row.ConflictMessage));
            Assert.Equal("Ctrl+Alt+P", controller.CurrentSettings.Hotkeys.PauseResume);
        }
    }

    [Fact]
    public async Task ConflictTaken_shows_conflict_and_restored_previous_shortcut_notice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var taken = HotkeyGesture.Parse("Ctrl+Shift+F9");
        var (vm, _, service, backend, _) = CreateFixture(configureBackend: b => b.BlockGesture(taken));
        using (service)
        using (vm)
        {
            vm.BeginCapture(HotkeyAction.ToggleLock);
            HotkeyAssignOutcome outcome = await vm.HandleCapturedKeyAsync(
                HotkeyAction.ToggleLock,
                taken.Modifiers,
                taken.Key,
                isModifierKey: false).WaitAsync(Bound, ct);

            HotkeyRowViewModel row = vm.GetRow(HotkeyAction.ToggleLock);
            Assert.Equal(HotkeyAssignOutcome.ConflictTaken, outcome);
            // LC-33 r3 NIT-5: requested shortcut is NOT active, but previous shortcut is restored and surfaced.
            Assert.False(row.IsRequestedActive);
            Assert.True(row.HasConflict);
            Assert.True(vm.HasAnyConflict);
            Assert.Contains("Ctrl+Shift+F9", row.ConflictMessage, StringComparison.Ordinal);
            Assert.True(row.HasRestoredGesture);
            Assert.Contains("Ctrl+Alt+L", row.RestoredGestureNotice, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Clear_unbinds_and_RestoreDefaults_reapplies_defaults_and_clears_conflicts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (vm, controller, service, _, _) = CreateFixture();
        using (service)
        using (vm)
        {
            await vm.ClearHotkeyAsync(HotkeyAction.ShowHideCaptions).WaitAsync(Bound, ct);

            HotkeyRowViewModel row = vm.GetRow(HotkeyAction.ShowHideCaptions);
            Assert.True(row.IsUnbound);
            Assert.False(row.IsRequestedActive);
            Assert.False(row.CanClear);
            Assert.Equal(string.Empty, controller.CurrentSettings.Hotkeys.ShowHideCaptions);
            Assert.Equal(HotkeyRegistrationStatus.Unbound, service.Snapshot.GetEntry(HotkeyAction.ShowHideCaptions).Status);
            Assert.True(vm.CanRestoreDefaults);

            await vm.RestoreDefaultsCommand.ExecuteAsync(null).WaitAsync(Bound, ct);

            Assert.Equal("Ctrl+Alt+C", controller.CurrentSettings.Hotkeys.ShowHideCaptions);
            Assert.Equal(HotkeyRegistrationStatus.Registered, service.Snapshot.GetEntry(HotkeyAction.ShowHideCaptions).Status);
            Assert.True(row.IsRequestedActive);
            Assert.False(vm.HasAnyConflict);
            Assert.False(vm.CanRestoreDefaults);
        }
    }

    [Fact]
    public void SnapshotChanged_ignores_stale_out_of_order_versions()
    {
        var dispatcher = new QueuedUiDispatcher();
        var (vm, _, service, _, _) = CreateFixture(dispatcher: dispatcher);
        using (service)
        using (vm)
        {
            var newerEntries = service.Snapshot.Entries.SetItem(
                (int)HotkeyAction.CycleMode,
                new HotkeyRegistrationEntry(
                    HotkeyAction.CycleMode,
                    HotkeyGesture.Parse("Ctrl+Shift+M"),
                    "Ctrl+Shift+M",
                    HotkeyRegistrationStatus.Registered,
                    HotkeyFixAction.None));
            var staleEntries = service.Snapshot.Entries.SetItem(
                (int)HotkeyAction.CycleMode,
                new HotkeyRegistrationEntry(
                    HotkeyAction.CycleMode,
                    HotkeyDefaults.CycleMode,
                    "Ctrl+Alt+M",
                    HotkeyRegistrationStatus.ConflictTaken,
                    HotkeyFixAction.ChangeHotkey));

            vm.ApplyHotkeySnapshot(new HotkeyRegistrationSnapshot(Version: 10, newerEntries));
            vm.ApplyHotkeySnapshot(new HotkeyRegistrationSnapshot(Version: 6, staleEntries));
            dispatcher.Pump();

            HotkeyRowViewModel row = vm.GetRow(HotkeyAction.CycleMode);
            Assert.True(row.IsRequestedActive);
            Assert.False(row.HasConflict);
            Assert.Equal(10, vm.AppliedHotkeyVersion);
        }
    }

    [Fact]
    public void CultureChanged_ignores_stale_out_of_order_delivery_and_updates_copy()
    {
        var dispatcher = new QueuedUiDispatcher();
        var (vm, _, service, _, localizer) = CreateFixture(dispatcher: dispatcher, culture: "en");
        using (service)
        using (vm)
        {
            Assert.Equal("Hotkeys", vm.PageHeading);

            localizer.SetCulture("vi");
            vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("vi"), version: 7));
            vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 4));
            dispatcher.Pump();

            Assert.Equal("Phím tắt", vm.PageHeading);
            Assert.Equal("Khôi phục mặc định", vm.RestoreDefaultsLabel);
            Assert.Equal("Đang hoạt động", vm.GetRow(HotkeyAction.ShowHideCaptions).StatusBadgeText);
        }
    }

    [Fact]
    public void SettingsChanged_ignores_stale_versions_and_preserves_active_recording_session()
    {
        var (vm, controller, service, _, localizer) = CreateFixture();
        using (service)
        using (vm)
        {
            vm.BeginCapture(HotkeyAction.ShowHideCaptions);
            HotkeyRowViewModel recordingRow = vm.GetRow(HotkeyAction.ShowHideCaptions);
            Assert.True(recordingRow.IsRecording);

            var newer = new AppSettings { Hotkeys = new HotkeySettingsModel { PauseResume = "Ctrl+Shift+P" } };
            controller.PublishSettingsSnapshot(version: 5, newer);

            Assert.True(recordingRow.IsRecording);
            Assert.Equal(localizer[HotkeySettingsViewModel.ResourceArea, "Capture_PressKeys"], recordingRow.GestureDisplay);
            Assert.Equal("Ctrl+Shift+P", vm.GetRow(HotkeyAction.PauseResume).GestureDisplay);

            // Stale version 2 must be ignored.
            var stale = new AppSettings { Hotkeys = new HotkeySettingsModel { PauseResume = "Ctrl+Alt+P" } };
            controller.PublishSettingsSnapshot(version: 2, stale);
            Assert.Equal("Ctrl+Shift+P", vm.GetRow(HotkeyAction.PauseResume).GestureDisplay);
        }
    }

    [Fact]
    public async Task Module_registers_nav_page_order_60_and_tray_navigation_cleans_up_on_stop()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        var trayNav = new TrayNavigationService();
        var mainWindow = new RecordingMainWindowService();
        using var backend = new TestHotkeyBackend();
        using var hotkeyService = new GlobalHotkeyService(backend);

        services.AddSingleton<IShellController>(new FakeShellController());
        services.AddSingleton<IGlobalHotkeyService>(hotkeyService);
        services.AddSingleton(new Localizer());
        services.AddSingleton<IUiDispatcher>(new InlineUiDispatcher());
        services.AddSingleton<ITrayNavigationService>(trayNav);
        services.AddSingleton<IMainWindowService>(mainWindow);

        var module = new HotkeySettingsModule();
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(AppContext.BaseDirectory, Path.Combine(Path.GetTempPath(), "subfloat-hotkeys-module-test")),
            "0.1.0");
        module.ConfigureServices(services, context);

        await using ServiceProvider provider = services.BuildServiceProvider();
        INavPage page = Assert.Single(provider.GetServices<INavPage>());
        Assert.Equal("hotkeys", page.Id);
        Assert.Equal(60, page.Order);
        Assert.Equal("Hotkeys", page.TitleArea);
        Assert.Equal("Nav_Title", page.TitleKey);
        Assert.Equal("hotkeys", page.Icon);

        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        Assert.False(trayNav.CanNavigate(TrayNavigationTarget.Hotkeys));

        await hosted.StartAsync(ct).WaitAsync(Bound, ct);
        Assert.True(trayNav.CanNavigate(TrayNavigationTarget.Hotkeys));
        Assert.True(trayNav.RequestNavigation(TrayNavigationTarget.Hotkeys));
        Assert.Equal(["hotkeys"], mainWindow.ShownPageIds);

        await hosted.StopAsync(ct).WaitAsync(Bound, ct);
        Assert.False(trayNav.CanNavigate(TrayNavigationTarget.Hotkeys));
    }

    [Fact]
    public void HotkeySettings_xaml_files_pass_token_lint_with_zero_violations()
    {
        string viewPath = Path.Combine(DesignTestPaths.AppRoot, "Features", "HotkeySettings", "HotkeySettingsView.xaml");
        string capturePath = Path.Combine(DesignTestPaths.AppRoot, "Features", "HotkeySettings", "HotkeyCaptureControl.xaml");

        Assert.True(File.Exists(viewPath), $"Expected {viewPath}");
        Assert.True(File.Exists(capturePath), $"Expected {capturePath}");

        IReadOnlyList<string> viewViolations = XamlTokenLinter.LintXaml(
            File.ReadAllText(viewPath),
            "Features/HotkeySettings/HotkeySettingsView.xaml",
            isDesignFile: false);
        IReadOnlyList<string> captureViolations = XamlTokenLinter.LintXaml(
            File.ReadAllText(capturePath),
            "Features/HotkeySettings/HotkeyCaptureControl.xaml",
            isDesignFile: false);

        Assert.True(viewViolations.Count == 0, "HotkeySettingsView violations:\n" + string.Join('\n', viewViolations));
        Assert.True(captureViolations.Count == 0, "HotkeyCaptureControl violations:\n" + string.Join('\n', captureViolations));
    }

    [Fact]
    public void Module_nav_page_does_not_retain_disposed_view_models_in_root_provider()
    {
        using var backend = new TestHotkeyBackend();
        using var hotkeyService = new GlobalHotkeyService(backend);
        var services = new ServiceCollection();
        services.AddSingleton<IShellController>(new FakeShellController());
        services.AddSingleton<IGlobalHotkeyService>(hotkeyService);
        services.AddSingleton(new Localizer());
        services.AddSingleton<IUiDispatcher>(new InlineUiDispatcher());

        var module = new HotkeySettingsModule();
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(AppContext.BaseDirectory, Path.Combine(Path.GetTempPath(), "subfloat-hotkeys-gc-test")),
            "0.1.0");
        module.ConfigureServices(services, context);

        // Disposable view models must never be registered in the root DI container (SPEC §4.9 RAM-light).
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(HotkeySettingsViewModel));

        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<HotkeySettingsViewModel>());
        Assert.Single(provider.GetServices<INavPage>());

        var vmRefs = new List<WeakReference>(50);
        for (int i = 0; i < 50; i++)
        {
            vmRefs.Add(CreateAndDisposeViewModel(provider));
        }

        // Also exercise INavPage.CreateContent() with a headless factory so the test never creates a WPF UserControl
        // or attaches a stray Dispatcher on an MTA xUnit thread-pool thread on Windows.
        var pageServices = new ServiceCollection();
        pageServices.AddSingleton<IShellController>(new FakeShellController());
        pageServices.AddSingleton<IGlobalHotkeyService>(hotkeyService);
        pageServices.AddSingleton(new Localizer());
        pageServices.AddSingleton<IUiDispatcher>(new InlineUiDispatcher());
        module.ConfigureServices(pageServices, context);
        // Register the headless factory AFTER ConfigureServices so last-registration-wins overrides WpfHotkeySettingsViewFactory on Windows.
        pageServices.AddSingleton<IHotkeySettingsViewFactory>(sp => new HeadlessFactory(sp));

        using ServiceProvider pageProvider = pageServices.BuildServiceProvider();
        Assert.IsType<HeadlessFactory>(pageProvider.GetRequiredService<IHotkeySettingsViewFactory>());
        INavPage page = Assert.Single(pageProvider.GetServices<INavPage>());

        var pageRefs = new List<WeakReference>(50);
        for (int i = 0; i < 50; i++)
        {
            pageRefs.Add(CreateAndDisposePage(page));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.Equal(0, vmRefs.Count(r => r.IsAlive));
        Assert.Equal(0, pageRefs.Count(r => r.IsAlive));
    }

    [Fact]
    public async Task BeginCapture_suspends_global_hotkeys_and_restores_on_cancel_assign_and_dispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (vm, _, service, backend, _) = CreateFixture();
        using (service)
        {
            var fired = new List<HotkeyAction>();
            service.ActionTriggered += fired.Add;

            Assert.Equal(4, backend.ActiveCount);

            // While recording: 0 active registrations in OS backend, so in-use combos cannot fire actions.
            vm.BeginCapture(HotkeyAction.ShowHideCaptions);
            Assert.Equal(0, backend.ActiveCount);
            backend.SimulatePress(GlobalHotkeyService.GetHotkeyId(HotkeyAction.PauseResume));
            Assert.Empty(fired);

            // Cancel restores all 4 hotkeys.
            vm.CancelCapture();
            Assert.Equal(4, backend.ActiveCount);

            // Invalid key during capture restores all 4 hotkeys.
            vm.BeginCapture(HotkeyAction.ShowHideCaptions);
            Assert.Equal(0, backend.ActiveCount);
            await vm.HandleCapturedKeyAsync(HotkeyAction.ShowHideCaptions, HotkeyModifiers.Alt, HotkeyKey.F4, isModifierKey: false).WaitAsync(Bound, ct);
            Assert.Equal(4, backend.ActiveCount);

            // Duplicate rejection restores all 4 hotkeys.
            vm.BeginCapture(HotkeyAction.ShowHideCaptions);
            Assert.Equal(0, backend.ActiveCount);
            HotkeyAssignOutcome dup = await vm.HandleCapturedKeyAsync(
                HotkeyAction.ShowHideCaptions,
                HotkeyModifiers.Control | HotkeyModifiers.Alt,
                HotkeyKey.P,
                isModifierKey: false).WaitAsync(Bound, ct);
            Assert.Equal(HotkeyAssignOutcome.RejectedDuplicate, dup);
            Assert.Equal(4, backend.ActiveCount);

            // Successful assign restores all 4 hotkeys with the new binding.
            vm.BeginCapture(HotkeyAction.ShowHideCaptions);
            Assert.Equal(0, backend.ActiveCount);
            HotkeyAssignOutcome assigned = await vm.HandleCapturedKeyAsync(
                HotkeyAction.ShowHideCaptions,
                HotkeyModifiers.Control | HotkeyModifiers.Shift,
                HotkeyKey.C,
                isModifierKey: false).WaitAsync(Bound, ct);
            Assert.Equal(HotkeyAssignOutcome.Assigned, assigned);
            Assert.Equal(4, backend.ActiveCount);

            // Closing/disposing mid-capture restores all 4 hotkeys.
            vm.BeginCapture(HotkeyAction.ToggleLock);
            Assert.Equal(0, backend.ActiveCount);
            vm.Dispose();
            Assert.Equal(4, backend.ActiveCount);
        }
    }

    [Fact]
    public async Task ConflictTaken_does_not_overwrite_working_shortcut_in_settings_across_restart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var taken = HotkeyGesture.Parse("Ctrl+Alt+K");
        var (vm, controller, service, _, _) = CreateFixture(configureBackend: b => b.BlockGesture(taken));
        using (service)
        using (vm)
        {
            HotkeyAssignOutcome outcome = await vm.AssignGestureAsync(HotkeyAction.ShowHideCaptions, taken).WaitAsync(Bound, ct);
            Assert.Equal(HotkeyAssignOutcome.ConflictTaken, outcome);
            Assert.Equal("Ctrl+Alt+C", controller.CurrentSettings.Hotkeys.ShowHideCaptions);

            // Simulate restart with the same blocked OS gesture: working shortcut still registers cleanly.
            using var restartedBackend = new TestHotkeyBackend();
            restartedBackend.BlockGesture(taken);
            using var restartedService = new GlobalHotkeyService(restartedBackend);
            HotkeyRegistrationSnapshot afterRestart = restartedService.ApplySettings(controller.CurrentSettings.Hotkeys);
            HotkeyRegistrationEntry entry = afterRestart.GetEntry(HotkeyAction.ShowHideCaptions);
            Assert.Equal(HotkeyRegistrationStatus.Registered, entry.Status);
            Assert.Equal(HotkeyDefaults.ShowHideCaptions, entry.Gesture);
        }
    }

    [Fact]
    public async Task Rapid_concurrent_assign_same_gesture_to_two_rows_never_persists_duplicate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var backend = new TestHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        var inner = new FakeShellController(new AppSettings());
        var gated = new GatedTestShellController(inner)
        {
            WriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        service.ApplySettings(inner.CurrentSettings.Hotkeys);

        var loc = new Localizer();
        loc.SetCulture("en");
        using var vm = new HotkeySettingsViewModel(gated, service, loc, new InlineUiDispatcher());

        HotkeyGesture gesture = HotkeyGesture.Parse("Ctrl+Alt+K");
        Task<HotkeyAssignOutcome> first = vm.AssignGestureAsync(HotkeyAction.ShowHideCaptions, gesture);
        Task<HotkeyAssignOutcome> second = vm.AssignGestureAsync(HotkeyAction.ToggleLock, gesture);

        gated.WriteGate.TrySetResult();
        HotkeyAssignOutcome[] outcomes = await Task.WhenAll(first, second).WaitAsync(Bound, ct);

        Assert.Contains(HotkeyAssignOutcome.Assigned, outcomes);
        Assert.Contains(HotkeyAssignOutcome.RejectedDuplicate, outcomes);
        Assert.NotEqual(inner.CurrentSettings.Hotkeys.ShowHideCaptions, inner.CurrentSettings.Hotkeys.ToggleLock);
    }

    [Fact]
    public async Task External_settings_change_during_in_flight_write_is_reconciled_and_write_faults_are_contained()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var backend = new TestHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        var inner = new FakeShellController(new AppSettings());
        var gated = new GatedTestShellController(inner)
        {
            WriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        service.ApplySettings(inner.CurrentSettings.Hotkeys);

        var loc = new Localizer();
        loc.SetCulture("en");
        using var vm = new HotkeySettingsViewModel(gated, service, loc, new InlineUiDispatcher());

        Task<HotkeyAssignOutcome> write = vm.AssignGestureAsync(HotkeyAction.CycleMode, HotkeyGesture.Parse("Ctrl+Shift+M"));
        await inner.UpdateSettingsAsync(s => s.Hotkeys.PauseResume = "Ctrl+Shift+P").WaitAsync(Bound, ct);
        gated.WriteGate.TrySetResult();
        await write.WaitAsync(Bound, ct);

        Assert.Equal("Ctrl+Shift+M", vm.GetRow(HotkeyAction.CycleMode).GestureDisplay);
        Assert.Equal("Ctrl+Shift+P", vm.GetRow(HotkeyAction.PauseResume).GestureDisplay);

        // Simulated write fault must not throw or leave settings/OS out of sync.
        gated.WriteGate = null;
        gated.NextWriteException = new InvalidOperationException("Simulated write error");
        Exception? ex = await Record.ExceptionAsync(() =>
            vm.AssignGestureAsync(HotkeyAction.ToggleLock, HotkeyGesture.Parse("Ctrl+Shift+L")).WaitAsync(Bound, ct));
        Assert.Null(ex);
        Assert.Equal("Ctrl+Alt+L", vm.GetRow(HotkeyAction.ToggleLock).GestureDisplay);
    }

    [Fact]
    public async Task Capture_cancel_during_in_flight_assign_keeps_os_hotkeys_in_sync_with_settings()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var backend = new TestHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        var inner = new FakeShellController(new AppSettings());
        var gated = new GatedTestShellController(inner)
        {
            WriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        service.ApplySettings(inner.CurrentSettings.Hotkeys);

        var loc = new Localizer();
        loc.SetCulture("en");
        using var vm = new HotkeySettingsViewModel(gated, service, loc, new InlineUiDispatcher());

        HotkeyGesture nextGesture = HotkeyGesture.Parse("Ctrl+Alt+K");
        Task<HotkeyAssignOutcome> assign = vm.AssignGestureAsync(HotkeyAction.ShowHideCaptions, nextGesture);

        // User starts and cancels capture on another row while Row A's settings write is still in flight.
        vm.BeginCapture(HotkeyAction.ToggleLock);
        Assert.Equal(0, backend.ActiveCount);
        vm.CancelCapture();

        gated.WriteGate.TrySetResult();
        HotkeyAssignOutcome outcome = await assign.WaitAsync(Bound, ct);

        Assert.Equal(HotkeyAssignOutcome.Assigned, outcome);
        Assert.Equal("Ctrl+Alt+K", inner.CurrentSettings.Hotkeys.ShowHideCaptions);
        HotkeyRegistrationEntry liveEntry = service.Snapshot.GetEntry(HotkeyAction.ShowHideCaptions);
        Assert.True(liveEntry.IsRegistered);
        Assert.Equal(nextGesture, liveEntry.Gesture);
        Assert.Equal(4, backend.ActiveCount);
    }

    [Fact]
    public async Task Startup_four_conflicts_surface_affected_shortcuts_in_en_and_vi_and_retry_clears_banner()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (vm, _, service, backend, localizer) = CreateFixture(
            culture: "en",
            configureBackend: b =>
            {
                b.BlockGesture(HotkeyDefaults.ShowHideCaptions, HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered);
                b.BlockGesture(HotkeyDefaults.ToggleLock, HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered);
                b.BlockGesture(HotkeyDefaults.CycleMode, HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered);
                b.BlockGesture(HotkeyDefaults.PauseResume, HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered);
            });
        using (service)
        using (vm)
        {
            Assert.True(vm.HasAnyConflict);
            Assert.True(vm.HasConflictDetail);
            Assert.Contains("4", vm.ConflictSummaryText, StringComparison.Ordinal);
            Assert.Contains("Ctrl+Alt+C", vm.ConflictDetailText, StringComparison.Ordinal);
            Assert.Contains("Ctrl+Alt+L", vm.ConflictDetailText, StringComparison.Ordinal);
            Assert.Contains("Ctrl+Alt+M", vm.ConflictDetailText, StringComparison.Ordinal);
            Assert.Contains("Ctrl+Alt+P", vm.ConflictDetailText, StringComparison.Ordinal);
            Assert.Contains("SubFloat", vm.ConflictDetailText, StringComparison.Ordinal);
            Assert.Equal("Retry registration", vm.RetryRegistrationLabel);

            // Live culture switch to Vietnamese updates summary, detail, retry label, and every row's conflict text.
            localizer.SetCulture("vi");
            Assert.Contains("4", vm.ConflictSummaryText, StringComparison.Ordinal);
            Assert.Contains("SubFloat", vm.ConflictDetailText, StringComparison.Ordinal);
            Assert.Contains("Ctrl+Alt+C", vm.ConflictDetailText, StringComparison.Ordinal);
            Assert.Equal("Thử đăng ký lại", vm.RetryRegistrationLabel);
            Assert.All(vm.Rows, row =>
            {
                Assert.True(row.HasConflict);
                Assert.Contains("SubFloat", row.ConflictMessage, StringComparison.Ordinal);
            });

            // Once the conflicting app or second SubFloat window closes, Retry registration clears every conflict.
            backend.UnblockAll();
            await vm.RetryRegistrationAsync().WaitAsync(Bound, ct);

            Assert.False(vm.HasAnyConflict);
            Assert.False(vm.HasConflictDetail);
            Assert.Equal(string.Empty, vm.ConflictSummaryText);
            Assert.Equal(string.Empty, vm.ConflictDetailText);
            Assert.Equal(4, backend.ActiveCount);
            Assert.All(vm.Rows, row =>
            {
                Assert.True(row.IsRequestedActive);
                Assert.False(row.HasConflict);
            });
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndDisposeViewModel(IServiceProvider provider)
    {
        HotkeySettingsViewModel vm = HotkeySettingsModule.CreateViewModel(provider);
        var weak = new WeakReference(vm);
        vm.Dispose();
        return weak;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndDisposePage(INavPage page)
    {
        object content = page.CreateContent();
        var weak = new WeakReference(content);
        ((IDisposable)content).Dispose();
        return weak;
    }

    private sealed class HeadlessFactory(IServiceProvider services) : IHotkeySettingsViewFactory
    {
        public object CreateView() => HotkeySettingsModule.CreateViewModel(services);
    }
}
