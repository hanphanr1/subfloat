using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Tests.Controller;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Hotkeys;

public sealed class GlobalHotkeyServiceTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public void ApplySettings_registers_default_hotkeys_with_mod_norepeat()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);

        HotkeyRegistrationSnapshot snapshot = service.ApplySettings(new HotkeySettings());

        Assert.False(snapshot.HasConflicts);
        Assert.Empty(snapshot.Conflicts);
        Assert.Equal(4, snapshot.Entries.Length);
        Assert.Equal(4, backend.ActiveRegistrations.Count);

        foreach (HotkeyBinding expected in HotkeyDefaults.All)
        {
            HotkeyRegistrationEntry entry = snapshot.GetEntry(expected.Action);
            Assert.Equal(HotkeyRegistrationStatus.Registered, entry.Status);
            Assert.Equal(expected.Gesture, entry.Gesture);
            Assert.Equal(HotkeyFixAction.None, entry.Fix);
            Assert.True(entry.IsRegistered);
            Assert.False(entry.HasConflict);
        }

        foreach (var (_, reg) in backend.ActiveRegistrations)
        {
            Assert.NotEqual(0u, reg.Modifiers & HotkeyWin32Constants.ModNoRepeat);
        }
    }

    [Fact]
    public void UnregisterAll_and_dispose_release_every_registered_hotkey()
    {
        var backend = new FakeHotkeyBackend();
        var service = new GlobalHotkeyService(backend, ownsBackend: true);

        service.ApplySettings(new HotkeySettings());
        Assert.Equal(4, backend.ActiveRegistrations.Count);

        service.UnregisterAll();
        Assert.Empty(backend.ActiveRegistrations);
        Assert.All(service.Snapshot.Entries, e => Assert.Equal(HotkeyRegistrationStatus.Unbound, e.Status));

        service.ApplySettings(new HotkeySettings());
        Assert.Equal(4, backend.ActiveRegistrations.Count);

        service.Dispose();
        Assert.Empty(backend.ActiveRegistrations);
        Assert.True(backend.Disposed);

        // Idempotent disposal.
        service.Dispose();
        Assert.Empty(backend.ActiveRegistrations);
    }

    [Fact]
    public void Rebind_unregisters_previous_gesture_and_registers_new_gesture_with_mod_norepeat()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);

        service.ApplySettings(new HotkeySettings());
        int registerCallsBefore = backend.RegisterCallCount;

        var newGesture = HotkeyGesture.Parse("Ctrl+Shift+M");
        HotkeyRegistrationSnapshot after = service.Rebind(HotkeyAction.CycleMode, newGesture);

        Assert.False(after.HasConflicts);
        Assert.Equal(newGesture, after.GetEntry(HotkeyAction.CycleMode).Gesture);
        Assert.Equal(HotkeyRegistrationStatus.Registered, after.GetEntry(HotkeyAction.CycleMode).Status);
        Assert.Equal(4, backend.ActiveRegistrations.Count);
        Assert.Equal(registerCallsBefore + 1, backend.RegisterCallCount);
        Assert.Equal(1, backend.UnregisterCallCount);

        // Rebinding to the exact same gesture is a no-op (no churn).
        int regAfter = backend.RegisterCallCount;
        int unregAfter = backend.UnregisterCallCount;
        service.Rebind(HotkeyAction.CycleMode, newGesture);
        Assert.Equal(regAfter, backend.RegisterCallCount);
        Assert.Equal(unregAfter, backend.UnregisterCallCount);

        // Unbinding releases the registration.
        HotkeyRegistrationSnapshot unbound = service.Rebind(HotkeyAction.CycleMode, HotkeyGesture.Empty);
        Assert.Equal(HotkeyRegistrationStatus.Unbound, unbound.GetEntry(HotkeyAction.CycleMode).Status);
        Assert.Equal(3, backend.ActiveRegistrations.Count);
    }

    [Fact]
    public void Taken_combination_reports_conflict_state_with_change_hotkey_fix_and_localized_copy()
    {
        using var backend = new FakeHotkeyBackend();
        backend.BlockGesture(HotkeyDefaults.ShowHideCaptions, HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered);

        using var service = new GlobalHotkeyService(backend);
        HotkeyRegistrationSnapshot snapshot = service.ApplySettings(new HotkeySettings());

        Assert.True(snapshot.HasConflicts);
        HotkeyRegistrationEntry conflict = Assert.Single(snapshot.Conflicts);
        Assert.Equal(HotkeyAction.ShowHideCaptions, conflict.Action);
        Assert.Equal(HotkeyDefaults.ShowHideCaptions, conflict.Gesture);
        Assert.Equal(HotkeyRegistrationStatus.ConflictTaken, conflict.Status);
        Assert.Equal(HotkeyFixAction.ChangeHotkey, conflict.Fix);
        Assert.Equal(HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered, conflict.Win32ErrorCode);
        Assert.True(conflict.HasConflict);
        Assert.False(conflict.IsRegistered);

        // Other 3 actions remain registered.
        Assert.Equal(3, backend.ActiveRegistrations.Count);
        Assert.Equal(HotkeyRegistrationStatus.Registered, snapshot.GetEntry(HotkeyAction.ToggleLock).Status);
        Assert.Equal(HotkeyRegistrationStatus.Registered, snapshot.GetEntry(HotkeyAction.CycleMode).Status);
        Assert.Equal(HotkeyRegistrationStatus.Registered, snapshot.GetEntry(HotkeyAction.PauseResume).Status);

        // Localized copy matches SPEC / DESIGN.md in both vi and en.
        var localizer = new Localizer();
        Assert.Equal("Phím tắt Ctrl+Alt+C đang được một ứng dụng khác sử dụng.", HotkeyCopy.FormatConflict(conflict, localizer));
        Assert.Equal("Đổi phím tắt", HotkeyCopy.FormatFix(conflict.Fix, localizer));

        localizer.SetCulture("en");
        Assert.Equal("Hotkey Ctrl+Alt+C is already used by another app.", HotkeyCopy.FormatConflict(conflict, localizer));
        Assert.Equal("Change hotkey", HotkeyCopy.FormatFix(conflict.Fix, localizer));

        // Once the external app releases the combination, re-applying settings recovers cleanly.
        backend.UnblockGesture(HotkeyDefaults.ShowHideCaptions);
        HotkeyRegistrationSnapshot recovered = service.ApplySettings(new HotkeySettings());
        Assert.False(recovered.HasConflicts);
        Assert.Equal(HotkeyRegistrationStatus.Registered, recovered.GetEntry(HotkeyAction.ShowHideCaptions).Status);
        Assert.Equal(4, backend.ActiveRegistrations.Count);
    }

    [Fact]
    public void Duplicate_gestures_report_conflict_duplicate_with_conflicting_action_and_fix()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);

        var settings = new HotkeySettings
        {
            ShowHideCaptions = "Ctrl+Alt+C",
            ToggleLock = "Ctrl+Alt+C",
            CycleMode = "Ctrl+Alt+M",
            PauseResume = "Ctrl+Alt+P",
        };

        HotkeyRegistrationSnapshot snapshot = service.ApplySettings(settings);

        Assert.True(snapshot.HasConflicts);
        Assert.Equal(HotkeyRegistrationStatus.Registered, snapshot.GetEntry(HotkeyAction.ShowHideCaptions).Status);

        HotkeyRegistrationEntry duplicate = snapshot.GetEntry(HotkeyAction.ToggleLock);
        Assert.Equal(HotkeyRegistrationStatus.ConflictDuplicate, duplicate.Status);
        Assert.Equal(HotkeyAction.ShowHideCaptions, duplicate.ConflictingAction);
        Assert.Equal(HotkeyFixAction.ChangeHotkey, duplicate.Fix);
        Assert.Equal(3, backend.ActiveRegistrations.Count);

        var localizer = new Localizer();
        string viMsg = HotkeyCopy.FormatConflict(duplicate, localizer);
        Assert.Contains("Ctrl+Alt+C", viMsg, StringComparison.Ordinal);
        localizer.SetCulture("en");
        string enMsg = HotkeyCopy.FormatConflict(duplicate, localizer);
        Assert.Contains("Ctrl+Alt+C", enMsg, StringComparison.Ordinal);
        Assert.NotEqual(viMsg, enMsg);
    }

    [Fact]
    public void Invalid_or_reserved_gesture_reports_invalid_gesture_without_blocking_valid_actions()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);

        var settings = new HotkeySettings
        {
            ShowHideCaptions = "Ctrl+Alt+C",
            ToggleLock = "Alt+F4", // OS-reserved
            CycleMode = "NotAValidKey",
            PauseResume = "", // Unbound
        };

        HotkeyRegistrationSnapshot snapshot = service.ApplySettings(settings);

        Assert.Equal(HotkeyRegistrationStatus.Registered, snapshot.GetEntry(HotkeyAction.ShowHideCaptions).Status);
        Assert.Equal(HotkeyRegistrationStatus.InvalidGesture, snapshot.GetEntry(HotkeyAction.ToggleLock).Status);
        Assert.Equal(HotkeyParseError.Reserved, snapshot.GetEntry(HotkeyAction.ToggleLock).ParseError);
        Assert.Equal(HotkeyFixAction.ChangeHotkey, snapshot.GetEntry(HotkeyAction.ToggleLock).Fix);

        Assert.Equal(HotkeyRegistrationStatus.InvalidGesture, snapshot.GetEntry(HotkeyAction.CycleMode).Status);
        Assert.Equal(HotkeyParseError.UnknownToken, snapshot.GetEntry(HotkeyAction.CycleMode).ParseError);
        Assert.Equal(HotkeyFixAction.ChangeHotkey, snapshot.GetEntry(HotkeyAction.CycleMode).Fix);

        Assert.Equal(HotkeyRegistrationStatus.Unbound, snapshot.GetEntry(HotkeyAction.PauseResume).Status);
        Assert.Equal(HotkeyFixAction.None, snapshot.GetEntry(HotkeyAction.PauseResume).Fix);
        Assert.Single(backend.ActiveRegistrations);
    }

    [Fact]
    public async Task Simulated_hotkey_press_invokes_matching_controller_commands()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        var target = new RecordingCommandTarget();
        using var dispatcher = new HotkeyCommandDispatcher(service, target);

        service.ApplySettings(new HotkeySettings());

        backend.SimulateGesturePress(HotkeyDefaults.ShowHideCaptions);
        backend.SimulateGesturePress(HotkeyDefaults.ToggleLock);
        backend.SimulateGesturePress(HotkeyDefaults.CycleMode);
        backend.SimulateGesturePress(HotkeyDefaults.PauseResume);

        await dispatcher.WhenIdleAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(
            ["ToggleOverlay", "ToggleLock", "CycleMode", "TogglePause"],
            target.Invocations);

        // Unknown id and presses after UnregisterAll are ignored.
        backend.SimulateIdPress(99999);
        service.UnregisterAll();
        backend.SimulateGesturePress(HotkeyDefaults.ShowHideCaptions);
        await dispatcher.WhenIdleAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(4, target.Invocations.Count);
    }

    [Fact]
    public async Task Simulated_hotkey_press_drives_real_app_controller()
    {
        await using var rig = new ControllerRig();
        await rig.Controller.InitializeAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        using var dispatcher = new HotkeyCommandDispatcher(service, new AppControllerHotkeyTarget(rig.Controller));

        service.ApplySettings(new HotkeySettings());

        // Show/hide captions (default visible = true -> false)
        backend.SimulateGesturePress(HotkeyDefaults.ShowHideCaptions);
        await rig.WaitForAsync(s => !s.OverlayVisible);

        // Toggle lock (default locked = true -> false)
        backend.SimulateGesturePress(HotkeyDefaults.ToggleLock);
        await rig.WaitForAsync(s => !s.OverlayLocked);

        // Cycle mode (default Dual -> Source)
        backend.SimulateGesturePress(HotkeyDefaults.CycleMode);
        await rig.WaitForAsync(s => s.Mode == CaptionMode.Source);

        // Pause/resume when Off starts captions -> Silence, then pauses -> Paused
        backend.SimulateGesturePress(HotkeyDefaults.PauseResume);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);

        backend.SimulateGesturePress(HotkeyDefaults.PauseResume);
        await rig.WaitForAsync(s => s.Status == AppStatus.Paused);

        await dispatcher.WhenIdleAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Failing_command_does_not_escape_to_hotkey_message_loop()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        var target = new RecordingCommandTarget { ThrowOnCommand = true };
        using var dispatcher = new HotkeyCommandDispatcher(service, target);

        service.ApplySettings(new HotkeySettings());

        // Must not throw synchronously or leave an unobserved task exception.
        backend.SimulateGesturePress(HotkeyDefaults.ToggleLock);
        await dispatcher.WhenIdleAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Single(target.Invocations);
    }

    [Fact]
    public void Snapshot_version_increases_monotonically_and_events_raise_outside_locks()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);

        List<long> versions = [];
        service.SnapshotChanged += snap =>
        {
            versions.Add(snap.Version);
            // Reading Snapshot inside callback must never deadlock.
            Assert.True(service.Snapshot.Version >= snap.Version);
        };

        service.ApplySettings(new HotkeySettings());
        service.Rebind(HotkeyAction.CycleMode, HotkeyGesture.Parse("Ctrl+Shift+M"));
        service.UnregisterAll();

        Assert.Equal([1L, 2L, 3L], versions);
    }

    private sealed class FakeHotkeyBackend : IHotkeyBackend
    {
        private readonly Dictionary<int, (uint Modifiers, uint VirtualKey)> active = [];
        private readonly Dictionary<(uint Modifiers, uint VirtualKey), int> blocked = [];

        public event Action<int>? HotkeyPressed;

        public IReadOnlyDictionary<int, (uint Modifiers, uint VirtualKey)> ActiveRegistrations => active;

        public int RegisterCallCount { get; private set; }

        public int UnregisterCallCount { get; private set; }

        public bool Disposed { get; private set; }

        public void BlockGesture(HotkeyGesture gesture, int win32ErrorCode)
        {
            Assert.True(VirtualKeyMapper.TryToVirtualKey(gesture.Key, out uint vk));
            uint mods = VirtualKeyMapper.ToWin32Modifiers(gesture.Modifiers);
            blocked[(mods, vk)] = win32ErrorCode;
        }

        public void UnblockGesture(HotkeyGesture gesture)
        {
            Assert.True(VirtualKeyMapper.TryToVirtualKey(gesture.Key, out uint vk));
            uint mods = VirtualKeyMapper.ToWin32Modifiers(gesture.Modifiers);
            blocked.Remove((mods, vk));
        }

        public bool TryRegister(int id, uint modifiers, uint virtualKey, out int errorCode)
        {
            RegisterCallCount++;
            if (blocked.TryGetValue((modifiers, virtualKey), out int err))
            {
                errorCode = err;
                return false;
            }

            foreach (var existing in active)
            {
                if (existing.Key != id && existing.Value == (modifiers, virtualKey))
                {
                    errorCode = HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered;
                    return false;
                }
            }

            active[id] = (modifiers, virtualKey);
            errorCode = 0;
            return true;
        }

        public bool Unregister(int id)
        {
            UnregisterCallCount++;
            return active.Remove(id);
        }

        public void SimulateIdPress(int id) => HotkeyPressed?.Invoke(id);

        public void SimulateGesturePress(HotkeyGesture gesture)
        {
            Assert.True(VirtualKeyMapper.TryToVirtualKey(gesture.Key, out uint vk));
            uint mods = VirtualKeyMapper.ToWin32Modifiers(gesture.Modifiers);
            foreach (var (id, reg) in active)
            {
                if (reg == (mods, vk))
                {
                    HotkeyPressed?.Invoke(id);
                    return;
                }
            }
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingCommandTarget : IHotkeyCommandTarget
    {
        private readonly Lock gate = new();
        private readonly List<string> invocations = [];

        public bool ThrowOnCommand { get; set; }

        public IReadOnlyList<string> Invocations
        {
            get
            {
                lock (gate)
                {
                    return [.. invocations];
                }
            }
        }

        public Task ToggleOverlayAsync() => Record("ToggleOverlay");

        public Task ToggleLockAsync() => Record("ToggleLock");

        public Task CycleModeAsync() => Record("CycleMode");

        public Task TogglePauseAsync() => Record("TogglePause");

        private Task Record(string name)
        {
            lock (gate)
            {
                invocations.Add(name);
            }

            return ThrowOnCommand ? Task.FromException(new InvalidOperationException("simulated failure")) : Task.CompletedTask;
        }
    }
}
