using System.Globalization;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Controller;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Languages;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Tray;

public sealed class TrayMenuControllerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Menu_contains_all_spec_groups_and_has_zero_inert_items()
    {
        var localizer = new Localizer();
        var nav = new TrayNavigationService();
        var shell = new FakeAppShell();
        var commands = new RecordingTrayCommandTarget();
        var processSupport = new StaticProcessCaptureAvailability(supported: true);

        using var controller = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            processSupport,
            initialSettings: new AppSettings());

        controller.ApplyState(new AppState(1, AppStatus.Listening, null, null, null, CaptionMode.Dual, OverlayVisible: true, OverlayLocked: true));

        TrayMenuModel menu = controller.Menu;

        // SPEC §5.3: Start/Pause, Show overlay, Lock position, Mode, Audio source, Source language, Target language, History, Settings, Quit.
        TrayMenuItemId[] expectedIds =
        [
            TrayMenuItemId.StartPause,
            TrayMenuItemId.ShowOverlay,
            TrayMenuItemId.LockPosition,
            TrayMenuItemId.Mode,
            TrayMenuItemId.AudioSource,
            TrayMenuItemId.SourceLanguage,
            TrayMenuItemId.TargetLanguage,
            TrayMenuItemId.History,
            TrayMenuItemId.Settings,
            TrayMenuItemId.Quit,
        ];

        foreach (TrayMenuItemId id in expectedIds)
        {
            Assert.NotNull(FindItem(menu.Items, id));
        }

        // Every leaf action item in the menu tree must be wired to a real action (zero inert items).
        List<TrayNavigationTarget> navigated = [];
        nav.NavigationRequested += navigated.Add;

        List<TrayMenuItemModel> leaves = CollectLeaves(menu.Items);
        Assert.NotEmpty(leaves);

        foreach (TrayMenuItemModel leaf in leaves)
        {
            Assert.False(string.IsNullOrWhiteSpace(leaf.Header), $"Leaf item {leaf.Id} has empty header.");
            Assert.NotNull(leaf.Action);

            int beforeCount = commands.Calls.Count + navigated.Count + shell.ExitRequests;
            await leaf.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
            int afterCount = commands.Calls.Count + navigated.Count + shell.ExitRequests;
            Assert.True(afterCount > beforeCount, $"Tray menu item {leaf.Id} ('{leaf.Header}') was inert.");
        }
    }

    [Fact]
    public async Task Checked_and_enabled_items_reflect_live_app_state_and_settings()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var nav = new TrayNavigationService();
        var shell = new FakeAppShell();
        var commands = new RecordingTrayCommandTarget();

        var settings = new AppSettings();
        settings.Audio.Source = AudioSourceKind.Microphone;
        settings.Languages.Source = "ja";
        settings.Languages.Target = "en";
        settings.Captions.Mode = CaptionMode.Translation;
        settings.Overlay.Locked = false;

        using var controller = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            initialSettings: settings);

        // Off state
        controller.ApplyState(new AppState(1, AppStatus.Off, null, null, null, CaptionMode.Translation, OverlayVisible: true, OverlayLocked: false));
        TrayMenuModel offMenu = controller.Menu;
        TrayMenuItemModel startPause = FindRequired(offMenu.Items, TrayMenuItemId.StartPause);
        TrayMenuItemModel showOverlay = FindRequired(offMenu.Items, TrayMenuItemId.ShowOverlay);
        TrayMenuItemModel lockPos = FindRequired(offMenu.Items, TrayMenuItemId.LockPosition);

        Assert.Equal("Start captions", startPause.Header);
        Assert.True(startPause.IsEnabled);
        Assert.False(showOverlay.IsEnabled);
        Assert.True(showOverlay.IsCheckable);
        Assert.True(showOverlay.IsChecked);
        Assert.True(lockPos.IsEnabled);
        Assert.True(lockPos.IsCheckable);
        Assert.False(lockPos.IsChecked);

        // Checked Mode submenu
        Assert.False(FindRequired(offMenu.Items, TrayMenuItemId.ModeSource).IsChecked);
        Assert.True(FindRequired(offMenu.Items, TrayMenuItemId.ModeTranslation).IsChecked);
        Assert.False(FindRequired(offMenu.Items, TrayMenuItemId.ModeDual).IsChecked);

        // Checked AudioSource submenu
        Assert.False(FindRequired(offMenu.Items, TrayMenuItemId.AudioSystem).IsChecked);
        Assert.True(FindRequired(offMenu.Items, TrayMenuItemId.AudioMicrophone).IsChecked);
        Assert.False(FindRequired(offMenu.Items, TrayMenuItemId.AudioApplication).IsChecked);

        // Checked Source/Target languages
        TrayMenuItemModel sourceMenu = FindRequired(offMenu.Items, TrayMenuItemId.SourceLanguage);
        Assert.Equal(LanguageCatalog.SourceLanguages.Count, sourceMenu.Children.Count);
        Assert.Single(sourceMenu.Children, c => c.IsChecked && c.Tag == "ja");

        TrayMenuItemModel targetMenu = FindRequired(offMenu.Items, TrayMenuItemId.TargetLanguage);
        Assert.Equal(LanguageCatalog.TargetLanguages.Count, targetMenu.Children.Count);
        Assert.Single(targetMenu.Children, c => c.IsChecked && c.Tag == "en");

        // Loading state disables Start/Pause, enables ShowOverlay
        controller.ApplyState(new AppState(2, AppStatus.Loading, null, null, null, CaptionMode.Translation, OverlayVisible: false, OverlayLocked: true));
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).IsEnabled);
        Assert.Equal("Loading model…", FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).Header);
        Assert.True(FindRequired(controller.Menu.Items, TrayMenuItemId.ShowOverlay).IsEnabled);
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.ShowOverlay).IsChecked);
        Assert.True(FindRequired(controller.Menu.Items, TrayMenuItemId.LockPosition).IsChecked);

        // Downloading state disables Start/Pause and ShowOverlay
        controller.ApplyState(new AppState(3, AppStatus.Downloading, null, null, null, CaptionMode.Translation, OverlayVisible: true, OverlayLocked: true));
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).IsEnabled);
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.ShowOverlay).IsEnabled);

        // Listening state -> Pause enabled
        controller.ApplyState(new AppState(4, AppStatus.Listening, null, null, null, CaptionMode.Dual, OverlayVisible: true, OverlayLocked: true));
        Assert.Equal("Pause", FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).Header);
        Assert.True(FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).IsEnabled);
        Assert.True(FindRequired(controller.Menu.Items, TrayMenuItemId.ShowOverlay).IsEnabled);

        // Paused state -> Resume listening enabled
        controller.ApplyState(new AppState(5, AppStatus.Paused, null, null, null, CaptionMode.Dual, OverlayVisible: true, OverlayLocked: true));
        Assert.Equal("Resume listening", FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).Header);
        Assert.True(FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).IsEnabled);

        // SetupRequired -> Start setup routes to Setup navigation target
        List<TrayNavigationTarget> navigated = [];
        nav.NavigationRequested += navigated.Add;
        controller.ApplyState(new AppState(6, AppStatus.SetupRequired, AppIssue.For(AppIssueCode.ModelMissing), null, null, CaptionMode.Dual, true, true));
        TrayMenuItemModel setupStart = FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause);
        Assert.Equal("Start setup", setupStart.Header);
        Assert.True(setupStart.IsEnabled);
        await setupStart.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal([TrayNavigationTarget.Setup], navigated);
    }

    [Fact]
    public async Task Application_audio_capture_is_hidden_when_unsupported_and_navigates_when_no_process_selected()
    {
        var localizer = new Localizer();
        var nav = new TrayNavigationService();
        var shell = new FakeAppShell();
        var commands = new RecordingTrayCommandTarget();

        using var unsupported = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: false),
            initialSettings: new AppSettings());

        Assert.Null(FindItem(unsupported.Menu.Items, TrayMenuItemId.AudioApplication));

        List<TrayNavigationTarget> navigated = [];
        nav.NavigationRequested += navigated.Add;

        using var supportedNoProcess = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            initialSettings: new AppSettings());

        TrayMenuItemModel appItem = FindRequired(supportedNoProcess.Menu.Items, TrayMenuItemId.AudioApplication);
        await appItem.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal([TrayNavigationTarget.Audio], navigated);
        Assert.Empty(commands.Calls);

        // When a process is already configured, selecting Application switches audio source directly.
        var withProcess = new AppSettings();
        withProcess.Audio.ProcessId = 4242;
        withProcess.Audio.ProcessName = "player";
        supportedNoProcess.ApplySettings(withProcess);

        TrayMenuItemModel appItemWithProcess = FindRequired(supportedNoProcess.Menu.Items, TrayMenuItemId.AudioApplication);
        await appItemWithProcess.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Contains("Audio:Application", commands.Calls);
    }

    [Fact]
    public async Task Hotkey_conflict_adds_actionable_fix_item_and_shortcut_hints_reflect_live_bindings()
    {
        var localizer = new Localizer();
        var nav = new TrayNavigationService();
        var shell = new FakeAppShell();
        var commands = new RecordingTrayCommandTarget();

        using var controller = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            initialSettings: new AppSettings());

        Assert.Null(FindItem(controller.Menu.Items, TrayMenuItemId.HotkeyConflict));

        var conflictSnap = new HotkeyRegistrationSnapshot(
            1,
            [
                new(HotkeyAction.ShowHideCaptions, HotkeyDefaults.ShowHideCaptions, "Ctrl+Alt+C", HotkeyRegistrationStatus.ConflictTaken, HotkeyFixAction.ChangeHotkey, Win32ErrorCode: 1409),
                new(HotkeyAction.ToggleLock, HotkeyDefaults.ToggleLock, "Ctrl+Alt+L", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.CycleMode, HotkeyDefaults.CycleMode, "Ctrl+Alt+M", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.PauseResume, HotkeyDefaults.PauseResume, "Ctrl+Alt+P", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
            ]);

        controller.ApplyHotkeys(conflictSnap);

        // Shortcut hints show registered gestures.
        Assert.Equal("Ctrl+Alt+L", FindRequired(controller.Menu.Items, TrayMenuItemId.LockPosition).InputGestureText);
        Assert.Equal("Ctrl+Alt+P", FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).InputGestureText);
        Assert.Equal(string.Empty, FindRequired(controller.Menu.Items, TrayMenuItemId.ShowOverlay).InputGestureText);

        // Conflict fix item is visible and navigates to Hotkeys settings.
        TrayMenuItemModel fixItem = FindRequired(controller.Menu.Items, TrayMenuItemId.HotkeyConflict);
        Assert.Contains("Ctrl+Alt+C", fixItem.Header, StringComparison.Ordinal);

        List<TrayNavigationTarget> navigated = [];
        nav.NavigationRequested += navigated.Add;
        await fixItem.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal([TrayNavigationTarget.Hotkeys], navigated);

        // Resolving conflict removes the menu item.
        var cleanSnap = new HotkeyRegistrationSnapshot(
            2,
            [
                new(HotkeyAction.ShowHideCaptions, HotkeyDefaults.ShowHideCaptions, "Ctrl+Alt+C", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.ToggleLock, HotkeyDefaults.ToggleLock, "Ctrl+Alt+L", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.CycleMode, HotkeyDefaults.CycleMode, "Ctrl+Alt+M", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.PauseResume, HotkeyDefaults.PauseResume, "Ctrl+Alt+P", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
            ]);

        controller.ApplyHotkeys(cleanSnap);
        Assert.Null(FindItem(controller.Menu.Items, TrayMenuItemId.HotkeyConflict));
        Assert.Equal("Ctrl+Alt+C", FindRequired(controller.Menu.Items, TrayMenuItemId.ShowOverlay).InputGestureText);
    }

    [Fact]
    public void Left_click_requests_main_window()
    {
        var localizer = new Localizer();
        var nav = new TrayNavigationService();
        var shell = new FakeAppShell();
        var commands = new RecordingTrayCommandTarget();

        List<TrayNavigationTarget> navigated = [];
        nav.NavigationRequested += navigated.Add;

        using var controller = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            initialSettings: new AppSettings());

        controller.HandleLeftClick();
        Assert.Equal([TrayNavigationTarget.MainWindow], navigated);
    }

    [Fact]
    public void Out_of_order_culture_state_and_hotkey_notifications_are_ignored_by_version()
    {
        var localizer = new Localizer();
        var nav = new TrayNavigationService();
        var shell = new FakeAppShell();
        var commands = new RecordingTrayCommandTarget();

        using var controller = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            initialSettings: new AppSettings());

        // Exercise PLAN Phase E rule: out-of-order CultureChanged.Version must be ignored.
        localizer.SetCulture("en"); // raises version 1
        Assert.Equal(1, controller.AppliedCultureVersion);
        Assert.Equal("Quit", FindRequired(controller.Menu.Items, TrayMenuItemId.Quit).Header);

        // Simulate a newer culture event (version 3) arriving before an older queued event (version 2).
        controller.OnCultureChanged(localizer, new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 3));
        Assert.Equal(3, controller.AppliedCultureVersion);

        // Stale event with version 2 (vi) arriving after version 3 must be ignored.
        localizer.SetCulture("vi"); // version 2 inside localizer, <= applied 3!
        Assert.Equal(3, controller.AppliedCultureVersion);
        Assert.Equal("Quit", FindRequired(controller.Menu.Items, TrayMenuItemId.Quit).Header);

        // Next truly newer version (4) applies cleanly.
        controller.OnCultureChanged(localizer, new CultureChangedEventArgs(CultureInfo.GetCultureInfo("vi"), version: 4));
        Assert.Equal(4, controller.AppliedCultureVersion);
        Assert.Equal("Thoát", FindRequired(controller.Menu.Items, TrayMenuItemId.Quit).Header);

        // Out-of-order AppState versions are ignored.
        controller.ApplyState(new AppState(5, AppStatus.Paused, null, null, null, CaptionMode.Source, true, true));
        Assert.Equal(TrayIconKind.Paused, controller.IconKind);
        Assert.Equal(5, controller.AppliedStateVersion);

        controller.ApplyState(new AppState(3, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true));
        Assert.Equal(TrayIconKind.Paused, controller.IconKind);
        Assert.Equal(5, controller.AppliedStateVersion);

        // Out-of-order HotkeyRegistrationSnapshot versions are ignored.
        var snap4 = new HotkeyRegistrationSnapshot(4, HotkeyRegistrationSnapshot.Empty.Entries);
        var snap2 = new HotkeyRegistrationSnapshot(
            2,
            [
                new(HotkeyAction.ShowHideCaptions, HotkeyDefaults.ShowHideCaptions, "Ctrl+Alt+C", HotkeyRegistrationStatus.ConflictTaken, HotkeyFixAction.ChangeHotkey, Win32ErrorCode: 1409),
                new(HotkeyAction.ToggleLock, HotkeyDefaults.ToggleLock, "Ctrl+Alt+L", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.CycleMode, HotkeyDefaults.CycleMode, "Ctrl+Alt+M", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.PauseResume, HotkeyDefaults.PauseResume, "Ctrl+Alt+P", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
            ]);

        controller.ApplyHotkeys(snap4);
        controller.ApplyHotkeys(snap2);
        Assert.Null(FindItem(controller.Menu.Items, TrayMenuItemId.HotkeyConflict));
    }

    [Fact]
    public async Task Real_app_controller_integration_updates_tray_state_tooltip_and_persists_menu_actions()
    {
        var initial = new AppSettings();
        initial.Translation.Provider = TranslationProvider.OpenAiCompatible;
        initial.Translation.ConsentGiven = true;
        initial.Translation.Endpoint.BaseUrl = "https://api.example.com/v1";

        await using var rig = new ControllerRig(initial);
        await rig.Controller.InitializeAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        var localizer = new Localizer();
        using var localizedState = new LocalizedAppState(localizer, rig.Controller);
        var nav = new TrayNavigationService();
        var shell = new FakeAppShell();

        using var tray = new TrayController(
            localizer,
            new AppControllerTrayCommandTarget(rig.Controller),
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            appController: rig.Controller,
            initialSettings: initial);

        // AC11: non-loopback endpoint shows remote indicator in tooltip immediately.
        Assert.Contains("Văn bản được gửi ra khỏi thiết bị này", tray.TooltipText, StringComparison.Ordinal);
        Assert.Equal(tray.TooltipText, tray.FormatTooltip(localizedState.Text));

        // Start captions via tray menu -> transitions to Silence.
        await FindRequired(tray.Menu.Items, TrayMenuItemId.StartPause).Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal("Tạm dừng", FindRequired(tray.Menu.Items, TrayMenuItemId.StartPause).Header);

        // Pause via tray menu -> Paused.
        await FindRequired(tray.Menu.Items, TrayMenuItemId.StartPause).Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await rig.WaitForAsync(s => s.Status == AppStatus.Paused);
        Assert.Equal(TrayIconKind.Paused, tray.IconKind);
        Assert.Equal("Tiếp tục nghe", FindRequired(tray.Menu.Items, TrayMenuItemId.StartPause).Header);

        // Switch mode to Source via tray menu.
        await FindRequired(tray.Menu.Items, TrayMenuItemId.ModeSource).Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await rig.WaitForAsync(s => s.Mode == CaptionMode.Source);
        Assert.True(FindRequired(tray.Menu.Items, TrayMenuItemId.ModeSource).IsChecked);

        // Toggle Show overlay & Lock position.
        await FindRequired(tray.Menu.Items, TrayMenuItemId.ShowOverlay).Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await rig.WaitForAsync(s => !s.OverlayVisible);
        Assert.False(FindRequired(tray.Menu.Items, TrayMenuItemId.ShowOverlay).IsChecked);

        await FindRequired(tray.Menu.Items, TrayMenuItemId.LockPosition).Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await rig.WaitForAsync(s => !s.OverlayLocked);
        Assert.False(FindRequired(tray.Menu.Items, TrayMenuItemId.LockPosition).IsChecked);

        // Change source language to ja and target language to en.
        TrayMenuItemModel jaSource = Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.SourceLanguage).Children, c => c.Tag == "ja");
        await jaSource.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        TrayMenuItemModel enTarget = Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.TargetLanguage).Children, c => c.Tag == "en");
        await enTarget.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);

        AppSettings updated = await rig.Controller.GetSettingsAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal("ja", updated.Languages.Source);
        Assert.Equal("en", updated.Languages.Target);

        // Live culture switch to English updates labels and tooltip.
        localizer.SetCulture("en");
        Assert.Equal("Resume listening", FindRequired(tray.Menu.Items, TrayMenuItemId.StartPause).Header);
        Assert.Contains("Text leaves this device", tray.TooltipText, StringComparison.Ordinal);
    }

    private static TrayMenuItemModel? FindItem(IReadOnlyList<TrayMenuItemModel> items, TrayMenuItemId id)
    {
        foreach (TrayMenuItemModel item in items)
        {
            if (item.Id == id)
            {
                return item;
            }

            if (item.Children.Count > 0)
            {
                TrayMenuItemModel? found = FindItem(item.Children, id);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static TrayMenuItemModel FindRequired(IReadOnlyList<TrayMenuItemModel> items, TrayMenuItemId id) =>
        FindItem(items, id) ?? throw new Xunit.Sdk.XunitException($"Tray menu item {id} not found.");

    private static List<TrayMenuItemModel> CollectLeaves(IReadOnlyList<TrayMenuItemModel> items)
    {
        List<TrayMenuItemModel> result = [];
        foreach (TrayMenuItemModel item in items)
        {
            if (item.IsSeparator)
            {
                continue;
            }

            if (item.Children.Count > 0)
            {
                result.AddRange(CollectLeaves(item.Children));
            }
            else
            {
                result.Add(item);
            }
        }

        return result;
    }

    private sealed class StaticProcessCaptureAvailability(bool supported) : IProcessCaptureAvailability
    {
        public bool IsSupported { get; } = supported;
    }

    private sealed class FakeAppShell : IAppShell
    {
        public event EventHandler? ActivationRequested
        {
            add { }
            remove { }
        }

        public int ExitRequests { get; private set; }

        public void RequestExit(int exitCode = ShellExitCodes.Ok) => ExitRequests++;
    }

    private sealed class RecordingTrayCommandTarget : ITrayCommandTarget
    {
        public List<string> Calls { get; } = [];

        public Task StartAsync() => Record("Start");

        public Task PauseAsync() => Record("Pause");

        public Task ResumeAsync() => Record("Resume");

        public Task ToggleOverlayAsync() => Record("ToggleOverlay");

        public Task ToggleLockAsync() => Record("ToggleLock");

        public Task SetModeAsync(CaptionMode mode) => Record($"Mode:{mode}");

        public Task SetAudioSourceAsync(AudioSourceKind source) => Record($"Audio:{source}");

        public Task SetSourceLanguageAsync(string languageCode) => Record($"SourceLang:{languageCode}");

        public Task SetTargetLanguageAsync(string languageCode) => Record($"TargetLang:{languageCode}");

        public Task<AppSettings> GetSettingsAsync() => Task.FromResult(new AppSettings());

        private Task Record(string call)
        {
            Calls.Add(call);
            return Task.CompletedTask;
        }
    }
}
