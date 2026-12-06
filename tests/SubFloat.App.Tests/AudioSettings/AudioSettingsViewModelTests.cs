using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.AudioPreferences;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Design;
using SubFloat.App.Tests.Shell;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.AudioPreferences;

public sealed class AudioSettingsViewModelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static (
        AudioSettingsViewModel ViewModel,
        FakeShellController Controller,
        FakeAudioDeviceEnumerator Devices,
        FakeAudioSessionEnumerator Sessions,
        FakeAudioCapabilityProvider Capability,
        FakeAudioLevelMonitor Monitor,
        FakeSystemSettingsLauncher Launcher,
        Localizer Localizer,
        FakeTimerTimeProvider Clock) CreateFixture(
        AppSettings? initialSettings = null,
        FakeAudioCapabilityProvider? capability = null,
        IUiDispatcher? dispatcher = null,
        string culture = "en")
    {
        var controller = new FakeShellController(initialSettings);
        var devices = new FakeAudioDeviceEnumerator();
        var sessions = new FakeAudioSessionEnumerator();
        FakeAudioCapabilityProvider cap = capability ?? FakeAudioCapabilityProvider.Supported();
        var monitor = new FakeAudioLevelMonitor();
        var launcher = new FakeSystemSettingsLauncher();
        var localizer = new Localizer();
        localizer.SetCulture(culture);
        var clock = new FakeTimerTimeProvider();
        IUiDispatcher ui = dispatcher ?? new InlineUiDispatcher();

        var vm = new AudioSettingsViewModel(
            controller,
            localizer,
            devices,
            sessions,
            cap,
            monitor,
            launcher,
            ui,
            clock);

        return (vm, controller, devices, sessions, cap, monitor, launcher, localizer, clock);
    }

    [Fact]
    public void SourcePicker_lists_System_Microphone_Application_when_supported()
    {
        var (vm, _, _, _, _, _, _, _, _) = CreateFixture();
        using (vm)
        {
            Assert.True(vm.IsApplicationCaptureSupported);
            Assert.False(vm.ShowApplicationUnsupportedNotice);
            Assert.Equal(
                [AudioSourceKind.System, AudioSourceKind.Microphone, AudioSourceKind.Application],
                vm.SourceChoices.Select(c => c.Kind).ToArray());
            Assert.True(vm.SourceChoices.Single(c => c.Kind == AudioSourceKind.System).IsSelected);
        }
    }

    [Fact]
    public async Task SourcePicker_hides_Application_with_localized_explanation_when_os_build_unsupported()
    {
        var initial = new AppSettings
        {
            Audio = new SubFloat.Core.Settings.AudioSettings
            {
                Source = AudioSourceKind.Application,
                ProcessId = 42,
                ProcessName = "player",
            },
        };

        var (vm, controller, _, _, _, _, _, _, _) = CreateFixture(
            initialSettings: initial,
            capability: FakeAudioCapabilityProvider.Unsupported(build: 18363));

        using (vm)
        {
            Assert.False(vm.IsApplicationCaptureSupported);
            Assert.True(vm.ShowApplicationUnsupportedNotice);
            Assert.Equal(
                [AudioSourceKind.System, AudioSourceKind.Microphone],
                vm.SourceChoices.Select(c => c.Kind).ToArray());
            Assert.Contains("19041", vm.ApplicationUnsupportedDetail, StringComparison.Ordinal);
            Assert.True(vm.ShowSwitchToSystemFix);

            CancellationToken ct = TestContext.Current.CancellationToken;
            await vm.SwitchToSystemAudioCommand.ExecuteAsync(null).WaitAsync(Bound, ct);

            Assert.Equal(AudioSourceKind.System, vm.SelectedSource);
            Assert.Equal(AudioSourceKind.System, controller.CurrentSettings.Audio.Source);
            Assert.False(vm.ShowSwitchToSystemFix);
        }
    }

    [Fact]
    public async Task Selecting_microphone_and_device_persists_settings_without_polling()
    {
        var (vm, controller, _, _, _, _, _, _, clock) = CreateFixture();
        using (vm)
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            await vm.SelectSourceCommand.ExecuteAsync(AudioSourceKind.Microphone).WaitAsync(Bound, ct);

            Assert.Equal(AudioSourceKind.Microphone, vm.SelectedSource);
            Assert.True(vm.IsMicrophoneSectionVisible);
            Assert.Equal(AudioSourceKind.Microphone, controller.CurrentSettings.Audio.Source);
            Assert.Equal(0, clock.ActiveTimerCount);

            await vm.SelectMicrophoneDeviceAsync("mic-headset").WaitAsync(Bound, ct);
            Assert.Equal("mic-headset", vm.SelectedMicrophoneDeviceId);
            Assert.Equal("mic-headset", controller.CurrentSettings.Audio.DeviceId);
        }
    }

    [Fact]
    public async Task NoDevice_state_shows_actionable_fix_and_clears_after_device_reconnects()
    {
        var (vm, _, devices, _, _, _, launcher, _, _) = CreateFixture();
        using (vm)
        {
            devices.RenderDevices = [];
            vm.RefreshDevicesCommand.Execute(null);

            Assert.True(vm.HasNoDevice);
            Assert.False(string.IsNullOrWhiteSpace(vm.NoDeviceTitle));
            Assert.False(string.IsNullOrWhiteSpace(vm.NoDeviceDetail));
            Assert.False(string.IsNullOrWhiteSpace(vm.NoDeviceFixLabel));

            vm.OpenDeviceFixCommand.Execute(null);
            Assert.Equal(1, launcher.SoundSettingsCalls);
            Assert.False(vm.ShowOpenSettingsFailedNotice);

            // Simulate launcher failure -> surfaces localized fallback notice rather than throwing.
            launcher.Succeeds = false;
            vm.OpenDeviceFixCommand.Execute(null);
            Assert.True(vm.ShowOpenSettingsFailedNotice);

            // Reconnect speaker and refresh -> no-device state clears.
            devices.RenderDevices = [new AudioDeviceInfo("render-1", "Studio Headphones", AudioDeviceFlow.Render, IsDefault: true)];
            vm.RefreshDevicesCommand.Execute(null);
            Assert.False(vm.HasNoDevice);
            Assert.Equal("Studio Headphones", vm.DefaultRenderDeviceName);

            // Switch to Microphone with no capture endpoints -> shows capture no-device state.
            devices.CaptureDevices = [];
            CancellationToken ct = TestContext.Current.CancellationToken;
            await vm.SelectSourceCommand.ExecuteAsync(AudioSourceKind.Microphone).WaitAsync(Bound, ct);
            Assert.True(vm.HasNoDevice);
        }
    }

    [Fact]
    public async Task AccessDenied_issue_offers_microphone_privacy_settings_fix()
    {
        var (vm, controller, _, _, _, _, launcher, _, _) = CreateFixture();
        using (vm)
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            await vm.SelectSourceCommand.ExecuteAsync(AudioSourceKind.Microphone).WaitAsync(Bound, ct);

            controller.PublishState(controller.State with
            {
                Version = controller.State.Version + 1,
                Status = AppStatus.Error,
                Issue = AppIssue.For(AppIssueCode.AudioAccessDenied),
            });

            Assert.True(vm.HasNoDevice);
            Assert.True(vm.IsAccessDenied);

            vm.OpenDeviceFixCommand.Execute(null);
            Assert.Equal(1, launcher.PrivacySettingsCalls);
            Assert.Equal(0, launcher.SoundSettingsCalls);
        }
    }

    [Fact]
    public async Task ProcessList_refresh_reconciles_in_place_without_flicker_or_reset()
    {
        var (vm, controller, _, sessions, _, _, _, _, _) = CreateFixture();
        using (vm)
        {
            sessions.Sessions =
            [
                new AudioSessionInfo(101, "browser", "Video Lecture", IsActive: true),
                new AudioSessionInfo(202, "player", "Local Clip", IsActive: false),
            ];

            CancellationToken ct = TestContext.Current.CancellationToken;
            await vm.SelectSourceCommand.ExecuteAsync(AudioSourceKind.Application).WaitAsync(Bound, ct);
            Assert.Equal(2, vm.ApplicationSessions.Count);

            AudioProcessItemViewModel browserRef = vm.ApplicationSessions[0];
            AudioProcessItemViewModel playerRef = vm.ApplicationSessions[1];
            Assert.Equal(101, browserRef.ProcessId);
            Assert.Equal(202, playerRef.ProcessId);

            // Select browser before refreshing.
            await vm.SelectProcessCommand.ExecuteAsync(browserRef).WaitAsync(Bound, ct);
            Assert.True(browserRef.IsSelected);
            Assert.Equal(101, controller.CurrentSettings.Audio.ProcessId);
            Assert.Equal("browser", controller.CurrentSettings.Audio.ProcessName);

            List<NotifyCollectionChangedAction> actions = [];
            vm.ApplicationSessions.CollectionChanged += (_, e) => actions.Add(e.Action);

            // Next refresh: player becomes Active (moves ahead), browser updates window title, new pid 303 joins.
            sessions.Sessions =
            [
                new AudioSessionInfo(202, "player", "Now Playing Clip", IsActive: true),
                new AudioSessionInfo(101, "browser", "Chapter 2", IsActive: true),
                new AudioSessionInfo(303, "meeting", "Team Call", IsActive: false, IsElevated: true),
            ];

            vm.RefreshProcessesCommand.Execute(null);

            Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
            Assert.Equal(3, vm.ApplicationSessions.Count);
            Assert.Same(playerRef, vm.ApplicationSessions[0]);
            Assert.Same(browserRef, vm.ApplicationSessions[1]);
            Assert.Equal("Chapter 2", browserRef.WindowTitle);
            Assert.True(browserRef.IsSelected);
            Assert.True(playerRef.IsActive);
            Assert.Equal(303, vm.ApplicationSessions[2].ProcessId);
            Assert.True(vm.ApplicationSessions[2].IsElevated);

            // Refresh when 202 exits -> removes only 202 without Reset.
            actions.Clear();
            sessions.Sessions =
            [
                new AudioSessionInfo(101, "browser", "Chapter 2", IsActive: true),
                new AudioSessionInfo(303, "meeting", "Team Call", IsActive: false, IsElevated: true),
            ];
            vm.RefreshProcessesCommand.Execute(null);

            Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
            Assert.Equal(2, vm.ApplicationSessions.Count);
            Assert.Same(browserRef, vm.ApplicationSessions[0]);
        }
    }

    [Fact]
    public async Task ProcessList_elevated_selection_and_include_children_persist()
    {
        var (vm, controller, _, sessions, _, _, _, _, _) = CreateFixture();
        using (vm)
        {
            sessions.Sessions =
            [
                new AudioSessionInfo(404, "adminapp", "Admin Tool", IsActive: true, IsElevated: true),
            ];

            CancellationToken ct = TestContext.Current.CancellationToken;
            await vm.SelectSourceCommand.ExecuteAsync(AudioSourceKind.Application).WaitAsync(Bound, ct);
            await vm.SelectProcessCommand.ExecuteAsync(vm.ApplicationSessions[0]).WaitAsync(Bound, ct);

            Assert.True(vm.IsSelectedProcessElevated);
            Assert.Equal(404, controller.CurrentSettings.Audio.ProcessId);

            vm.IncludeChildren = false;
            await vm.FlushPendingWritesAsync().WaitAsync(Bound, ct);
            Assert.False(controller.CurrentSettings.Audio.IncludeChildren);
        }
    }

    [Fact]
    public async Task LevelTest_starts_restarts_on_source_change_and_stops_on_dispose()
    {
        var (vm, _, _, _, _, monitor, _, _, _) = CreateFixture();
        using (vm)
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            await vm.ToggleLevelTestCommand.ExecuteAsync(null).WaitAsync(Bound, ct);
            Assert.True(vm.LevelMeter.IsActive);
            Assert.Equal(1, monitor.StartCallCount);
            Assert.Equal(AudioSourceKind.System, monitor.LastStartedSettings?.Source);

            monitor.EmitSample(0.4f, 0.6f);
            Assert.True(vm.LevelMeter.ScaleX > 0.5);

            // Switching source while monitoring restarts the monitor on the new source.
            await vm.SelectSourceCommand.ExecuteAsync(AudioSourceKind.Microphone).WaitAsync(Bound, ct);
            Assert.Equal(2, monitor.StartCallCount);
            Assert.Equal(AudioSourceKind.Microphone, monitor.LastStartedSettings?.Source);
        }

        // Dispose must stop and dispose the monitor.
        Assert.False(monitor.IsRunning);
        Assert.True(monitor.StopCallCount >= 1);
        Assert.Equal(1, monitor.DisposeCallCount);
    }

    [Fact]
    public void CultureChanged_ignores_stale_out_of_order_delivery_and_updates_copy()
    {
        var dispatcher = new QueuedUiDispatcher();
        var (vm, _, _, _, _, _, _, localizer, _) = CreateFixture(dispatcher: dispatcher, culture: "en");
        using (vm)
        {
            string enHeading = vm.PageHeading;
            Assert.Equal("Audio", enHeading);

            localizer.SetCulture("vi");
            vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("vi"), version: 4));
            vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 2));
            dispatcher.Pump();

            Assert.Equal("Âm thanh", vm.PageHeading);
            Assert.Equal("Âm thanh hệ thống", vm.SourceChoices[0].Label);
        }
    }

    [Fact]
    public void SettingsChanged_ignores_stale_versions_and_syncs_newer_external_changes()
    {
        var (vm, controller, _, _, _, _, _, _, _) = CreateFixture();
        using (vm)
        {
            var newer = new AppSettings { Audio = new SubFloat.Core.Settings.AudioSettings { Source = AudioSourceKind.Microphone, DeviceId = "mic-headset" } };
            controller.PublishSettingsSnapshot(version: 5, newer);
            Assert.Equal(AudioSourceKind.Microphone, vm.SelectedSource);
            Assert.Equal("mic-headset", vm.SelectedMicrophoneDeviceId);

            // Stale version 3 must be ignored.
            var stale = new AppSettings { Audio = new SubFloat.Core.Settings.AudioSettings { Source = AudioSourceKind.System } };
            controller.PublishSettingsSnapshot(version: 3, stale);
            Assert.Equal(AudioSourceKind.Microphone, vm.SelectedSource);
        }
    }

    [Fact]
    public async Task Module_registers_nav_page_order_30_and_tray_navigation_cleans_up_on_stop()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        var trayNav = new TrayNavigationService();
        var mainWindow = new RecordingMainWindowService();

        services.AddSingleton<IShellController>(new FakeShellController());
        services.AddSingleton(new Localizer());
        services.AddSingleton<IUiDispatcher>(new InlineUiDispatcher());
        services.AddSingleton<TimeProvider>(new FakeTimerTimeProvider());
        services.AddSingleton<IAudioSourceFactory>(new FakeFactory());
        services.AddSingleton<ITrayNavigationService>(trayNav);
        services.AddSingleton<IMainWindowService>(mainWindow);

        var module = new AudioSettingsModule();
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(AppContext.BaseDirectory, Path.Combine(Path.GetTempPath(), "subfloat-audio-module-test")),
            "0.1.0");
        module.ConfigureServices(services, context);

        await using ServiceProvider provider = services.BuildServiceProvider();
        INavPage page = Assert.Single(provider.GetServices<INavPage>());
        Assert.Equal("audio", page.Id);
        Assert.Equal(30, page.Order);
        Assert.Equal("Audio", page.TitleArea);
        Assert.Equal("Nav_Title", page.TitleKey);
        Assert.Equal("audio", page.Icon);

        IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
        Assert.False(trayNav.CanNavigate(TrayNavigationTarget.Audio));

        await hosted.StartAsync(ct).WaitAsync(Bound, ct);
        Assert.True(trayNav.CanNavigate(TrayNavigationTarget.Audio));
        Assert.True(trayNav.RequestNavigation(TrayNavigationTarget.Audio));
        Assert.Equal(["audio"], mainWindow.ShownPageIds);

        await hosted.StopAsync(ct).WaitAsync(Bound, ct);
        Assert.False(trayNav.CanNavigate(TrayNavigationTarget.Audio));
    }

    [Fact]
    public void AudioSettingsView_xaml_uses_ScaleTransform_for_meter_and_passes_token_lint()
    {
        string xamlPath = Path.Combine(DesignTestPaths.AppRoot, "Features", "AudioSettings", "AudioSettingsView.xaml");
        Assert.True(File.Exists(xamlPath), $"Expected AudioSettingsView.xaml at {xamlPath}");

        string xaml = File.ReadAllText(xamlPath);
        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(xaml, "Features/AudioSettings/AudioSettingsView.xaml", isDesignFile: false);
        Assert.True(violations.Count == 0, "XAML lint violations:\n" + string.Join('\n', violations));

        XDocument doc = XDocument.Parse(xaml);
        XElement? meterFill = doc.Descendants().FirstOrDefault(e => e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "LevelMeterFill"));
        Assert.NotNull(meterFill);

        // Must bind ScaleTransform.ScaleX and MUST NOT bind Width/Height/Margin to level.
        bool hasScaleTransformBinding = meterFill!.Descendants()
            .Any(e => e.Name.LocalName == "ScaleTransform"
                && (e.Attribute("ScaleX")?.Value.Contains("LevelMeter.ScaleX", StringComparison.Ordinal) ?? false));
        Assert.True(hasScaleTransformBinding, "LevelMeterFill must use ScaleTransform.ScaleX (zero layout animation).");
        Assert.Null(meterFill.Attribute("Width"));

        // MINOR-7: Application rows must use RadioButton (native UIA SelectionItemPattern) + check glyph (never colour alone).
        XElement? processStyle = doc.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "Style"
            && e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "Audio.ProcessRowRadio"));
        Assert.NotNull(processStyle);
        Assert.Equal("RadioButton", processStyle!.Attribute("TargetType")?.Value);
        Assert.Contains(processStyle.Descendants(), e => e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "CheckGlyph"));
    }

    [Fact]
    public void Module_nav_page_does_not_retain_disposed_view_models_in_root_provider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IShellController>(new FakeShellController());
        services.AddSingleton(new Localizer());
        services.AddSingleton<IUiDispatcher>(new InlineUiDispatcher());
        services.AddSingleton<TimeProvider>(new FakeTimerTimeProvider());
        services.AddSingleton<IAudioSourceFactory>(new FakeFactory());
        services.AddSingleton<IWindowsAudioDeviceEnumerator>(new FakeAudioDeviceEnumerator());
        services.AddSingleton<IAudioSessionEnumerator>(new FakeAudioSessionEnumerator());
        services.AddSingleton<IAudioCapabilityProvider>(FakeAudioCapabilityProvider.Supported());
        services.AddSingleton<ISystemSettingsLauncher>(new FakeSystemSettingsLauncher());

        var module = new AudioSettingsModule();
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(AppContext.BaseDirectory, Path.Combine(Path.GetTempPath(), "subfloat-audio-gc-test")),
            "0.1.0");
        module.ConfigureServices(services, context);

        // Disposable view models must never be registered in the root DI container (SPEC §4.9 RAM-light).
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(AudioSettingsViewModel));

        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<AudioSettingsViewModel>());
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
        pageServices.AddSingleton(new Localizer());
        pageServices.AddSingleton<IUiDispatcher>(new InlineUiDispatcher());
        pageServices.AddSingleton<TimeProvider>(new FakeTimerTimeProvider());
        pageServices.AddSingleton<IAudioSourceFactory>(new FakeFactory());
        pageServices.AddSingleton<IWindowsAudioDeviceEnumerator>(new FakeAudioDeviceEnumerator());
        pageServices.AddSingleton<IAudioSessionEnumerator>(new FakeAudioSessionEnumerator());
        pageServices.AddSingleton<IAudioCapabilityProvider>(FakeAudioCapabilityProvider.Supported());
        pageServices.AddSingleton<ISystemSettingsLauncher>(new FakeSystemSettingsLauncher());
        module.ConfigureServices(pageServices, context);
        // Register the headless factory AFTER ConfigureServices so last-registration-wins overrides WpfAudioSettingsViewFactory on Windows.
        pageServices.AddSingleton<IAudioSettingsViewFactory>(sp => new HeadlessFactory(sp));

        using ServiceProvider pageProvider = pageServices.BuildServiceProvider();
        Assert.IsType<HeadlessFactory>(pageProvider.GetRequiredService<IAudioSettingsViewFactory>());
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
    public async Task External_settings_change_during_in_flight_write_is_reconciled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var inner = new FakeShellController(new AppSettings());
        var gated = new GatedTestShellController(inner)
        {
            WriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var loc = new Localizer();
        loc.SetCulture("en");

        using var vm = new AudioSettingsViewModel(
            gated,
            loc,
            new FakeAudioDeviceEnumerator(),
            new FakeAudioSessionEnumerator(),
            FakeAudioCapabilityProvider.Supported(),
            new FakeAudioLevelMonitor(),
            new FakeSystemSettingsLauncher(),
            new InlineUiDispatcher(),
            new FakeTimerTimeProvider());

        Task write = vm.SelectSourceAsync(AudioSourceKind.Microphone);
        // NIT-1: source chips remain enabled while write is in flight (no dimming flash).
        Assert.True(vm.SelectSourceCommand.CanExecute(AudioSourceKind.System));

        await inner.UpdateSettingsAsync(s => s.Audio.IncludeChildren = false).WaitAsync(Bound, ct);
        gated.WriteGate.TrySetResult();
        await write.WaitAsync(Bound, ct);
        await vm.FlushPendingWritesAsync().WaitAsync(Bound, ct);

        Assert.Equal(AudioSourceKind.Microphone, vm.SelectedSource);
        Assert.False(inner.CurrentSettings.Audio.IncludeChildren);
        Assert.False(vm.IncludeChildren);
    }

    [Fact]
    public async Task UpdateSettingsAsync_fault_is_contained_and_resyncs_cleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var inner = new FakeShellController(new AppSettings());
        var gated = new GatedTestShellController(inner)
        {
            NextWriteException = new InvalidOperationException("Simulated store failure"),
        };
        var loc = new Localizer();
        loc.SetCulture("en");

        using var vm = new AudioSettingsViewModel(
            gated,
            loc,
            new FakeAudioDeviceEnumerator(),
            new FakeAudioSessionEnumerator(),
            FakeAudioCapabilityProvider.Supported(),
            new FakeAudioLevelMonitor(),
            new FakeSystemSettingsLauncher(),
            new InlineUiDispatcher(),
            new FakeTimerTimeProvider());

        Exception? ex = await Record.ExceptionAsync(() => vm.SelectSourceAsync(AudioSourceKind.Microphone).WaitAsync(Bound, ct));
        Assert.Null(ex);
        Assert.Equal(AudioSourceKind.System, vm.SelectedSource);
    }

    [Fact]
    public async Task LevelTest_auto_stops_after_MaxLevelTestDuration_and_disarms_timer()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (vm, _, _, _, _, monitor, _, _, clock) = CreateFixture();
        using (vm)
        {
            await vm.ToggleLevelTestCommand.ExecuteAsync(null).WaitAsync(Bound, ct);
            Assert.True(vm.LevelMeter.IsActive);
            Assert.True(monitor.IsRunning);
            Assert.Equal(1, clock.ActiveTimerCount);

            clock.Advance(AudioSettingsViewModel.MaxLevelTestDuration);

            Assert.False(vm.LevelMeter.IsActive);
            Assert.False(monitor.IsRunning);
            Assert.Equal(0, clock.ActiveTimerCount);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndDisposeViewModel(IServiceProvider provider)
    {
        AudioSettingsViewModel vm = AudioSettingsModule.CreateViewModel(provider);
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

    private sealed class HeadlessFactory(IServiceProvider services) : IAudioSettingsViewFactory
    {
        public object CreateView() => AudioSettingsModule.CreateViewModel(services);
    }

    private sealed class FakeFactory : IAudioSourceFactory
    {
        public Core.Audio.IAudioSource Create(SubFloat.Core.Settings.AudioSettings audio) =>
            throw new NotSupportedException();

        public AppIssueCode Classify(Exception failure) => AppIssueCode.AudioDeviceLost;
    }

    [Fact]
    public async Task Exactly_one_refresh_devices_button_is_visible_with_and_without_devices()
    {
        // SPEC §5.4 gate 6: one visible control per intent. The no-device banner owns the refresh action while it
        // shows; otherwise the active device card header does.
        XDocument view = XamlVisibilityGuards.Load("Features", "AudioSettings", "AudioSettingsView.xaml");
        IReadOnlyList<XElement> refreshButtons = XamlVisibilityGuards.ButtonsBoundTo(view, "RefreshDevicesCommand");
        Assert.Equal(3, refreshButtons.Count);

        var (vm, _, devices, _, _, _, _, _, _) = CreateFixture();
        using (vm)
        {
            CancellationToken ct = TestContext.Current.CancellationToken;

            void AssertSingleVisible(string scenario, string expectedName)
            {
                var state = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [nameof(AudioSettingsViewModel.HasNoDevice)] = vm.HasNoDevice,
                    [nameof(AudioSettingsViewModel.IsSystemSectionVisible)] = vm.IsSystemSectionVisible,
                    [nameof(AudioSettingsViewModel.IsMicrophoneSectionVisible)] = vm.IsMicrophoneSectionVisible,
                };

                IReadOnlyList<string> visible = XamlVisibilityGuards.VisibleNames(refreshButtons, state);
                Assert.True(
                    visible.Count == 1,
                    $"{scenario}: expected exactly one visible refresh button, saw [{string.Join(", ", visible)}].");
                Assert.Equal(expectedName, visible[0]);
            }

            vm.RefreshDevicesCommand.Execute(null);
            Assert.False(vm.HasNoDevice);
            AssertSingleVisible("System with a playback device", "SystemCardRefreshButton");

            devices.RenderDevices = [];
            vm.RefreshDevicesCommand.Execute(null);
            Assert.True(vm.HasNoDevice);
            AssertSingleVisible("System without a playback device", "NoDeviceRefreshButton");

            devices.CaptureDevices = [];
            await vm.SelectSourceCommand.ExecuteAsync(AudioSourceKind.Microphone).WaitAsync(Bound, ct);
            Assert.True(vm.HasNoDevice);
            AssertSingleVisible("Microphone without a capture device", "NoDeviceRefreshButton");

            devices.CaptureDevices = [new AudioDeviceInfo("mic-desk", "Desk Microphone", AudioDeviceFlow.Capture, IsDefault: true)];
            vm.RefreshDevicesCommand.Execute(null);
            Assert.False(vm.HasNoDevice);
            AssertSingleVisible("Microphone with a capture device", "MicrophoneCardRefreshButton");
        }
    }
}
