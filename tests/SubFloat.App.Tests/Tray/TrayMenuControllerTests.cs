using System.Globalization;
using System.IO;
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
    public async Task Menu_contains_all_spec_groups_and_every_enabled_leaf_has_observable_effect()
    {
        var localizer = new Localizer();
        var nav = new TrayNavigationService();
        List<TrayNavigationTarget> navigated = [];
        using IDisposable navRegistration = nav.RegisterHandler(navigated.Add);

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

        // Every enabled leaf item in the menu tree must produce a real observable effect (zero inert items).
        List<TrayMenuItemModel> leaves = CollectLeaves(menu.Items);
        Assert.NotEmpty(leaves);

        foreach (TrayMenuItemModel leaf in leaves)
        {
            Assert.False(string.IsNullOrWhiteSpace(leaf.Header), $"Leaf item {leaf.Id} has empty header.");
            Assert.True(leaf.IsEnabled, $"Leaf item {leaf.Id} ('{leaf.Header}') expected enabled with handlers registered.");
            Assert.NotNull(leaf.Action);

            int beforeCount = commands.Calls.Count + navigated.Count + shell.ExitRequests;
            await leaf.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
            int afterCount = commands.Calls.Count + navigated.Count + shell.ExitRequests;
            Assert.True(afterCount > beforeCount, $"Tray menu item {leaf.Id} ('{leaf.Header}') was inert.");
        }
    }

    [Fact]
    public async Task Offline_hint_item_shows_only_while_offline_translation_runs_and_opens_translation_settings()
    {
        var localizer = new Localizer();
        var nav = new TrayNavigationService();
        List<TrayNavigationTarget> navigated = [];
        using IDisposable navRegistration = nav.RegisterHandler(navigated.Add);
        using var controller = new TrayController(
            localizer,
            new RecordingTrayCommandTarget(),
            new FakeAppShell(),
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            initialSettings: new AppSettings());

        controller.ApplyState(new AppState(1, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true));
        Assert.Null(FindItem(controller.Menu.Items, TrayMenuItemId.OfflineHint));

        controller.ApplyState(new AppState(2, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true, OfflineTranslation: true));
        TrayMenuItemModel hint = FindRequired(controller.Menu.Items, TrayMenuItemId.OfflineHint);
        Assert.Equal(localizer["Translation", "Hint_OfflineBasic"], hint.Header);
        Assert.True(hint.IsEnabled);
        await hint.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(TrayNavigationTarget.Settings, Assert.Single(navigated));

        controller.ApplyState(new AppState(3, AppStatus.Listening, null, null, null, CaptionMode.Source, true, true, OfflineTranslation: true));
        Assert.Null(FindItem(controller.Menu.Items, TrayMenuItemId.OfflineHint));

        controller.ApplyState(new AppState(4, AppStatus.Off, null, null, null, CaptionMode.Dual, true, true, OfflineTranslation: true));
        Assert.Null(FindItem(controller.Menu.Items, TrayMenuItemId.OfflineHint));
    }

    [Theory]
    [InlineData(AppStatus.Listening, CaptionMode.Dual, true, true)]
    [InlineData(AppStatus.Paused, CaptionMode.Translation, true, true)]
    [InlineData(AppStatus.Listening, CaptionMode.Source, true, false)]
    [InlineData(AppStatus.Loading, CaptionMode.Dual, true, false)]
    [InlineData(AppStatus.Listening, CaptionMode.Dual, false, false)]
    public void Offline_hint_needs_running_offline_translation_in_a_translating_mode(
        AppStatus status, CaptionMode mode, bool offline, bool expected) =>
        Assert.Equal(expected, new AppState(1, status, null, null, null, mode, true, true, offline).ShowsOfflineHint);

    [Fact]
    public async Task Unregistered_navigation_targets_are_disabled_and_enable_live_when_handlers_register()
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

        controller.ApplyState(new AppState(1, AppStatus.SetupRequired, AppIssue.For(AppIssueCode.ModelMissing), null, null, CaptionMode.Dual, true, true));
        controller.ApplyHotkeys(new HotkeyRegistrationSnapshot(
            1,
            [
                new(HotkeyAction.ShowHideCaptions, HotkeyDefaults.ShowHideCaptions, "Ctrl+Alt+C", HotkeyRegistrationStatus.ConflictTaken, HotkeyFixAction.ChangeHotkey, Win32ErrorCode: 1409),
                new(HotkeyAction.ToggleLock, HotkeyDefaults.ToggleLock, "Ctrl+Alt+L", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.CycleMode, HotkeyDefaults.CycleMode, "Ctrl+Alt+M", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.PauseResume, HotkeyDefaults.PauseResume, "Ctrl+Alt+P", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
            ]));

        // With zero navigation handlers registered, none of the 6 navigation-dependent entry points are clickable/inert.
        Assert.False(controller.CanHandleLeftClick);
        Assert.False(controller.HandleLeftClick());
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).IsEnabled);
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.AudioApplication).IsEnabled);
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.HotkeyConflict).IsEnabled);
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.History).IsEnabled);
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.Settings).IsEnabled);

        // Meanwhile every enabled leaf item still triggers a real controller command or Quit.
        foreach (TrayMenuItemModel leaf in CollectLeaves(controller.Menu.Items).Where(i => i.IsEnabled))
        {
            int before = commands.Calls.Count + shell.ExitRequests;
            await leaf.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
            Assert.True(commands.Calls.Count + shell.ExitRequests > before, $"Enabled item {leaf.Id} had no effect.");
        }

        // Registering handlers for Settings and MainWindow enables only those targets immediately.
        List<TrayNavigationTarget> navigated = [];
        int updatedEvents = 0;
        controller.Updated += () => updatedEvents++;

        using (nav.RegisterHandler(navigated.Add, TrayNavigationTarget.MainWindow, TrayNavigationTarget.Settings))
        {
            Assert.True(updatedEvents > 0);
            Assert.True(controller.CanHandleLeftClick);
            Assert.True(controller.HandleLeftClick());
            Assert.True(FindRequired(controller.Menu.Items, TrayMenuItemId.Settings).IsEnabled);
            Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.History).IsEnabled);

            await FindRequired(controller.Menu.Items, TrayMenuItemId.Settings).Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
            Assert.Equal([TrayNavigationTarget.MainWindow, TrayNavigationTarget.Settings], navigated);
        }

        // Disposing the handler token disables those targets again cleanly.
        Assert.False(controller.CanHandleLeftClick);
        Assert.False(FindRequired(controller.Menu.Items, TrayMenuItemId.Settings).IsEnabled);
    }

    [Fact]
    public async Task Checked_and_enabled_items_reflect_live_app_state_and_settings()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var nav = new TrayNavigationService();
        List<TrayNavigationTarget> navigated = [];
        using IDisposable navRegistration = nav.RegisterHandler(navigated.Add);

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
        controller.ApplyState(new AppState(6, AppStatus.SetupRequired, AppIssue.For(AppIssueCode.ModelMissing), null, null, CaptionMode.Dual, true, true));
        TrayMenuItemModel setupStart = FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause);
        Assert.Equal("Start setup", setupStart.Header);
        Assert.True(setupStart.IsEnabled);
        await setupStart.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal([TrayNavigationTarget.Setup], navigated);

        // Verify Vietnamese setup label is distinct from "Cài đặt" (Settings).
        localizer.SetCulture("vi");
        Assert.Equal("Bắt đầu thiết lập", FindRequired(controller.Menu.Items, TrayMenuItemId.StartPause).Header);
        Assert.Equal("Cài đặt", FindRequired(controller.Menu.Items, TrayMenuItemId.Settings).Header);
    }

    [Fact]
    public async Task Failed_selection_commands_keep_previous_checked_items()
    {
        var commands = new ScriptedTrayCommandTarget { FailAllSelections = true };
        using var tray = new TrayController(
            new Localizer(),
            commands,
            new FakeAppShell(),
            new TrayNavigationService(),
            new StaticProcessCaptureAvailability(supported: true));

        // Failing source language command keeps "auto" checked.
        TrayMenuItemModel jaSource = Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.SourceLanguage).Children, c => c.Tag == "ja");
        await jaSource.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal("auto", Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.SourceLanguage).Children, c => c.IsChecked).Tag);

        // Failing target language command keeps "vi" checked.
        TrayMenuItemModel enTarget = Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.TargetLanguage).Children, c => c.Tag == "en");
        await enTarget.Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal("vi", Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.TargetLanguage).Children, c => c.IsChecked).Tag);

        // Failing audio source command keeps System checked.
        await FindRequired(tray.Menu.Items, TrayMenuItemId.AudioMicrophone).Action!().WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(FindRequired(tray.Menu.Items, TrayMenuItemId.AudioSystem).IsChecked);
        Assert.False(FindRequired(tray.Menu.Items, TrayMenuItemId.AudioMicrophone).IsChecked);
    }

    [Fact]
    public async Task Out_of_order_selection_completions_keep_latest_user_choice()
    {
        var commands = new ScriptedTrayCommandTarget();
        using var tray = new TrayController(
            new Localizer(),
            commands,
            new FakeAppShell(),
            new TrayNavigationService(),
            new StaticProcessCaptureAvailability(supported: true));

        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.NextSelectionGate = slow.Task;
        Task first = Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.TargetLanguage).Children, c => c.Tag == "en").Action!();

        commands.NextSelectionGate = null;
        Task second = Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.TargetLanguage).Children, c => c.Tag == "ja").Action!();

        await second.WaitAsync(Bound, TestContext.Current.CancellationToken);
        slow.SetResult();
        await first.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal("ja", Assert.Single(FindRequired(tray.Menu.Items, TrayMenuItemId.TargetLanguage).Children, c => c.IsChecked).Tag);
    }

    [Fact]
    public async Task Remote_endpoint_enabled_in_settings_updates_indicator_when_captions_start()
    {
        await using var rig = new ControllerRig(new AppSettings());
        await rig.Controller.InitializeAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var tray = new TrayController(
            new Localizer(),
            new AppControllerTrayCommandTarget(rig.Controller),
            new FakeAppShell(),
            new TrayNavigationService(),
            new StaticProcessCaptureAvailability(supported: true),
            appController: rig.Controller);

        Assert.False(tray.IsRemoteEndpointActive);

        await rig.Controller.UpdateSettingsAsync(s =>
        {
            s.Translation.Provider = TranslationProvider.OpenAiCompatible;
            s.Translation.ConsentGiven = true;
            s.Translation.Endpoint.BaseUrl = "https://api.example.com/v1";
        }).WaitAsync(Bound, TestContext.Current.CancellationToken);

        await rig.Controller.StartAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        await tray.WhenSettingsRefreshedAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        // Without ever opening the context menu, the tooltip must carry the AC11 indicator once captions run.
        Assert.True(tray.IsRemoteEndpointActive);
        Assert.Contains("Văn bản được gửi ra khỏi thiết bị này", tray.TooltipText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Synchronous_settings_source_does_not_wedge_subsequent_refreshes()
    {
        var commands = new ScriptedTrayCommandTarget();
        using var tray = new TrayController(
            new Localizer(),
            commands,
            new FakeAppShell(),
            new TrayNavigationService(),
            new StaticProcessCaptureAvailability(supported: true));

        await tray.RefreshSettingsAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.False(tray.IsRemoteEndpointActive);

        commands.Settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        commands.Settings.Translation.ConsentGiven = true;
        commands.Settings.Translation.Endpoint.BaseUrl = "https://api.example.com/v1";

        await tray.RefreshSettingsAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.True(tray.IsRemoteEndpointActive);
    }

    [Fact]
    public void Throwing_navigation_handler_does_not_escape_left_click_and_notifies_remaining_handlers()
    {
        var nav = new TrayNavigationService();
        using var tray = new TrayController(
            new Localizer(),
            new RecordingTrayCommandTarget(),
            new FakeAppShell(),
            nav,
            new StaticProcessCaptureAvailability(supported: true));

        using IDisposable failing = nav.RegisterHandler(
            _ => throw new InvalidOperationException("window creation failed"),
            TrayNavigationTarget.MainWindow);

        bool handledOnlyFailing = true;
        Exception? ex1 = Record.Exception(() => handledOnlyFailing = tray.HandleLeftClick());
        Assert.Null(ex1);
        Assert.False(handledOnlyFailing);

        List<TrayNavigationTarget> healthyHits = [];
        using IDisposable healthy = nav.RegisterHandler(healthyHits.Add, TrayNavigationTarget.MainWindow);

        bool handledWithSecond = false;
        Exception? ex2 = Record.Exception(() => handledWithSecond = tray.HandleLeftClick());
        Assert.Null(ex2);
        Assert.True(handledWithSecond);
        Assert.Equal([TrayNavigationTarget.MainWindow], healthyHits);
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
        using IDisposable navRegistration = nav.RegisterHandler(navigated.Add, TrayNavigationTarget.Audio);

        using var supportedNoProcess = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            initialSettings: new AppSettings());

        TrayMenuItemModel appItem = FindRequired(supportedNoProcess.Menu.Items, TrayMenuItemId.AudioApplication);
        Assert.True(appItem.IsEnabled);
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
        List<TrayNavigationTarget> navigated = [];
        using IDisposable navRegistration = nav.RegisterHandler(navigated.Add, TrayNavigationTarget.Hotkeys);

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

        // Conflict fix item is visible, enabled, and navigates to Hotkeys settings.
        TrayMenuItemModel fixItem = FindRequired(controller.Menu.Items, TrayMenuItemId.HotkeyConflict);
        Assert.True(fixItem.IsEnabled);
        Assert.Contains("Ctrl+Alt+C", fixItem.Header, StringComparison.Ordinal);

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
    public void Left_click_requests_main_window_when_handler_registered()
    {
        var localizer = new Localizer();
        var nav = new TrayNavigationService();
        var shell = new FakeAppShell();
        var commands = new RecordingTrayCommandTarget();

        List<TrayNavigationTarget> navigated = [];
        using IDisposable registration = nav.RegisterHandler(navigated.Add, TrayNavigationTarget.MainWindow);

        using var controller = new TrayController(
            localizer,
            commands,
            shell,
            nav,
            new StaticProcessCaptureAvailability(supported: true),
            initialSettings: new AppSettings());

        Assert.True(controller.CanHandleLeftClick);
        Assert.True(controller.HandleLeftClick());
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
    public void Version_guard_survives_concurrent_out_of_order_delivery()
    {
        using var tray = new TrayController(
            new Localizer(),
            new RecordingTrayCommandTarget(),
            new FakeAppShell(),
            new TrayNavigationService(),
            new StaticProcessCaptureAvailability(supported: true));

        Parallel.For(1, 2001, new ParallelOptions { MaxDegreeOfParallelism = 4 }, v =>
            tray.ApplyState(new AppState(v, v % 2 == 0 ? AppStatus.Listening : AppStatus.Paused, null, null, null, CaptionMode.Dual, true, true)));

        Assert.Equal(2000, tray.AppliedStateVersion);
        Assert.Equal(TrayIconKind.Listening, tray.IconKind);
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

    private sealed class ScriptedTrayCommandTarget : ITrayCommandTarget
    {
        public AppSettings Settings { get; } = new();

        public bool FailAllSelections { get; set; }

        public Task? NextSelectionGate { get; set; }

        public Task StartAsync() => Task.CompletedTask;

        public Task PauseAsync() => Task.CompletedTask;

        public Task ResumeAsync() => Task.CompletedTask;

        public Task ToggleOverlayAsync() => Task.CompletedTask;

        public Task ToggleLockAsync() => Task.CompletedTask;

        public Task SetModeAsync(CaptionMode mode) => Task.CompletedTask;

        public Task SetAudioSourceAsync(AudioSourceKind source) => RunSelection();

        public Task SetSourceLanguageAsync(string languageCode) => RunSelection();

        public Task SetTargetLanguageAsync(string languageCode) => RunSelection();

        public Task<AppSettings> GetSettingsAsync() => Task.FromResult(Settings);

        private Task RunSelection() =>
            FailAllSelections
                ? Task.FromException(new IOException("settings save failed"))
                : NextSelectionGate ?? Task.CompletedTask;
    }
}
