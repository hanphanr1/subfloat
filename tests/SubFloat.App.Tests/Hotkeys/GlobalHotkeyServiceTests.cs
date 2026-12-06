using System.Collections.Concurrent;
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
        Assert.Equal(4, backend.ActiveCount);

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
        Assert.Equal(4, backend.ActiveCount);

        service.UnregisterAll();
        Assert.Equal(0, backend.ActiveCount);
        Assert.All(service.Snapshot.Entries, e => Assert.Equal(HotkeyRegistrationStatus.Unbound, e.Status));

        service.ApplySettings(new HotkeySettings());
        Assert.Equal(4, backend.ActiveCount);

        service.Dispose();
        Assert.Equal(0, backend.ActiveCount);
        Assert.True(backend.Disposed);

        // Idempotent disposal.
        service.Dispose();
        Assert.Equal(0, backend.ActiveCount);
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
        Assert.Equal(4, backend.ActiveCount);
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
        Assert.Equal(3, backend.ActiveCount);
    }

    [Fact]
    public void Rebind_to_taken_gesture_restores_previous_working_binding_while_reporting_conflict()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        service.ApplySettings(new HotkeySettings());

        var taken = HotkeyGesture.Parse("Ctrl+Shift+F9");
        backend.BlockGesture(taken, HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered);

        HotkeyRegistrationSnapshot snap = service.Rebind(HotkeyAction.ToggleLock, taken);
        HotkeyRegistrationEntry entry = snap.GetEntry(HotkeyAction.ToggleLock);

        Assert.Equal(HotkeyRegistrationStatus.ConflictTaken, entry.Status);
        Assert.Equal(HotkeyFixAction.ChangeHotkey, entry.Fix);
        Assert.Equal(HotkeyDefaults.ToggleLock, entry.RestoredGesture);
        Assert.Equal(4, backend.ActiveCount);

        // The previous working shortcut still fires until the user picks a free replacement.
        List<HotkeyAction> fired = [];
        service.ActionTriggered += fired.Add;
        backend.SimulateGesturePress(HotkeyDefaults.ToggleLock);
        Assert.Equal([HotkeyAction.ToggleLock], fired);

        // Rebinding back to the restored gesture promotes directly to Registered without conflict.
        HotkeyRegistrationSnapshot promoted = service.Rebind(HotkeyAction.ToggleLock, HotkeyDefaults.ToggleLock);
        Assert.False(promoted.HasConflicts);
        Assert.Equal(HotkeyRegistrationStatus.Registered, promoted.GetEntry(HotkeyAction.ToggleLock).Status);
        Assert.Equal(4, backend.ActiveCount);
    }

    [Fact]
    public void Rebind_to_duplicate_gesture_keeps_previous_working_binding()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        service.ApplySettings(new HotkeySettings());

        HotkeyRegistrationSnapshot snap = service.Rebind(HotkeyAction.ToggleLock, HotkeyDefaults.ShowHideCaptions);
        HotkeyRegistrationEntry entry = snap.GetEntry(HotkeyAction.ToggleLock);

        Assert.Equal(HotkeyRegistrationStatus.ConflictDuplicate, entry.Status);
        Assert.Equal(HotkeyAction.ShowHideCaptions, entry.ConflictingAction);
        Assert.Equal(HotkeyFixAction.ChangeHotkey, entry.Fix);
        Assert.Equal(HotkeyDefaults.ToggleLock, entry.RestoredGesture);
        Assert.True(entry.IsRegistered);
        Assert.Equal(4, backend.ActiveCount);

        // Previous shortcut still works until the user chooses a non-duplicate binding.
        List<HotkeyAction> fired = [];
        service.ActionTriggered += fired.Add;
        backend.SimulateGesturePress(HotkeyDefaults.ToggleLock);
        Assert.Equal([HotkeyAction.ToggleLock], fired);
    }

    [Fact]
    public void Backend_exception_maps_to_registration_failed_and_keeps_snapshot_consistent_with_os()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        service.ApplySettings(new HotkeySettings());

        backend.ThrowOnRegister = true;
        Exception? ex = Record.Exception(() => service.ApplySettings(new HotkeySettings { ShowHideCaptions = "Ctrl+Shift+F8" }));

        Assert.Null(ex);
        HotkeyRegistrationEntry failed = service.Snapshot.GetEntry(HotkeyAction.ShowHideCaptions);
        Assert.Equal(HotkeyRegistrationStatus.RegistrationFailed, failed.Status);
        Assert.Equal(HotkeyFixAction.ChangeHotkey, failed.Fix);
        Assert.False(failed.IsRegistered);

        int snapRegistered = service.Snapshot.Entries.Count(e => e.IsRegistered);
        Assert.Equal(3, snapRegistered);
        Assert.Equal(snapRegistered, backend.ActiveCount);
    }

    [Fact]
    public async Task Ui_thread_mutation_racing_background_mutation_does_not_deadlock()
    {
        using var backend = new UiAffineBackend();
        using var service = new GlobalHotkeyService(backend);
        backend.RunOnUi(() => service.ApplySettings(new HotkeySettings()));
        backend.EnteredOffThreadMarshal.Reset();

        var uiDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Post(() =>
        {
            // Simulate Application.Exit running UnregisterAll on the UI thread while a background Rebind marshals in.
            backend.EnteredOffThreadMarshal.Wait(TimeSpan.FromSeconds(5));
            service.UnregisterAll();
            uiDone.SetResult();
        });

        Task bg = Task.Run(
            () => service.Rebind(HotkeyAction.CycleMode, HotkeyGesture.Parse("Ctrl+Shift+F7")),
            TestContext.Current.CancellationToken);

        await Task.WhenAll(bg, uiDone.Task).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(service.Snapshot.Entries.Count(e => e.IsRegistered), backend.ActiveCount);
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
        Assert.Equal(3, backend.ActiveCount);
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
        Assert.Equal(4, backend.ActiveCount);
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
        Assert.Equal(3, backend.ActiveCount);

        var localizer = new Localizer();
        string viMsg = HotkeyCopy.FormatConflict(duplicate, localizer);
        Assert.Contains("Ctrl+Alt+C", viMsg, StringComparison.Ordinal);
        localizer.SetCulture("en");
        string enMsg = HotkeyCopy.FormatConflict(duplicate, localizer);
        Assert.Contains("Ctrl+Alt+C", enMsg, StringComparison.Ordinal);
        Assert.NotEqual(viMsg, enMsg);
    }

    [Fact]
    public void Swapping_two_gestures_in_one_apply_does_not_self_conflict()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);

        service.ApplySettings(new HotkeySettings());
        var swapped = new HotkeySettings { ShowHideCaptions = "Ctrl+Alt+L", ToggleLock = "Ctrl+Alt+C" };
        HotkeyRegistrationSnapshot snap = service.ApplySettings(swapped);

        Assert.False(snap.HasConflicts);
        Assert.Equal(4, backend.ActiveCount);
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
        Assert.Equal(1, backend.ActiveCount);
    }

    [Fact]
    public async Task Cross_thread_rebind_blocking_in_backend_does_not_deadlock_with_concurrent_hotkey_press()
    {
        using var enteredRegister = new ManualResetEventSlim(false);
        using var pressHandled = new ManualResetEventSlim(false);
        using var backend = new BlockingRegisterBackend(enteredRegister, pressHandled);
        using var service = new GlobalHotkeyService(backend);

        // Seed ShowHideCaptions without blocking first.
        backend.BlockNextRegister = false;
        service.Rebind(HotkeyAction.ShowHideCaptions, HotkeyDefaults.ShowHideCaptions);

        List<HotkeyAction> triggered = [];
        service.ActionTriggered += a =>
        {
            triggered.Add(a);
            pressHandled.Set();
        };

        // Background thread calls Rebind, which enters backend.TryRegister and waits for a UI-thread press to complete.
        backend.BlockNextRegister = true;
        Task<HotkeyRegistrationSnapshot> rebindTask = Task.Run(
            () => service.Rebind(HotkeyAction.CycleMode, HotkeyDefaults.CycleMode),
            TestContext.Current.CancellationToken);

        Assert.True(enteredRegister.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), "Rebind never reached backend.TryRegister.");

        // Deliver a WM_HOTKEY press from the "UI thread" while TryRegister is blocked.
        // If GlobalHotkeyService held the same lock across TryRegister and OnBackendHotkeyPressed, this would deadlock.
        backend.SimulateIdPress(GlobalHotkeyService.GetHotkeyId(HotkeyAction.ShowHideCaptions));

        HotkeyRegistrationSnapshot snap = await rebindTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal([HotkeyAction.ShowHideCaptions], triggered);
        Assert.Equal(HotkeyRegistrationStatus.Registered, snap.GetEntry(HotkeyAction.CycleMode).Status);
    }

    [Fact]
    public async Task Simulated_hotkey_press_invokes_matching_controller_commands_off_caller_thread()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        var target = new RecordingCommandTarget();
        using var dispatcher = new HotkeyCommandDispatcher(service, target);

        service.ApplySettings(new HotkeySettings());

        int wmHotkeyThreadId = 0;
        var senderThread = new Thread(() =>
        {
            wmHotkeyThreadId = Environment.CurrentManagedThreadId;
            backend.SimulateGesturePress(HotkeyDefaults.ShowHideCaptions);
            backend.SimulateGesturePress(HotkeyDefaults.ToggleLock);
            backend.SimulateGesturePress(HotkeyDefaults.CycleMode);
            backend.SimulateGesturePress(HotkeyDefaults.PauseResume);
        })
        {
            IsBackground = true,
        };
        senderThread.Start();
        Assert.True(senderThread.Join(TimeSpan.FromSeconds(5)));

        await dispatcher.WhenIdleAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(
            ["ToggleOverlay", "ToggleLock", "CycleMode", "TogglePause"],
            target.Invocations);
        Assert.DoesNotContain(wmHotkeyThreadId, target.CallerThreadIds);

        // Unknown id and presses after UnregisterAll are ignored.
        backend.SimulateIdPress(99999);
        service.UnregisterAll();
        backend.SimulateGesturePress(HotkeyDefaults.ShowHideCaptions);
        await dispatcher.WhenIdleAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(4, target.Invocations.Count);
    }

    [Fact]
    public async Task Hung_command_does_not_head_of_line_block_subsequent_hotkeys()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        var overlayDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new HangingPauseTarget(overlayDone);
        using var dispatcher = new HotkeyCommandDispatcher(service, target);

        service.ApplySettings(new HotkeySettings());

        // PauseResume hangs forever; ShowHideCaptions pressed immediately after must still execute promptly.
        backend.SimulateIdPress(GlobalHotkeyService.GetHotkeyId(HotkeyAction.PauseResume));
        backend.SimulateIdPress(GlobalHotkeyService.GetHotkeyId(HotkeyAction.ShowHideCaptions));

        await overlayDone.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, target.OverlayToggles);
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
    public async Task Concurrent_apply_rebind_press_and_unregister_stress_stays_consistent()
    {
        using var backend = new FakeHotkeyBackend();
        using var service = new GlobalHotkeyService(backend);
        int handlerErrors = 0;

        service.ActionTriggered += _ => { };
        service.SnapshotChanged += s =>
        {
            if (s.Entries.Length != 4)
            {
                Interlocked.Increment(ref handlerErrors);
            }
        };

        string[] gestures = ["Ctrl+Alt+C", "Ctrl+Alt+L", "Ctrl+Alt+M", "Ctrl+Alt+P", "Ctrl+Shift+F1", "Ctrl+Shift+F2"];
        Task[] workers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            var rng = new Random(100 + w);
            for (int i = 0; i < 1000; i++)
            {
                switch (rng.Next(4))
                {
                    case 0:
                        service.ApplySettings(new HotkeySettings());
                        break;
                    case 1:
                        service.Rebind((HotkeyAction)rng.Next(4), HotkeyGesture.Parse(gestures[rng.Next(gestures.Length)]));
                        break;
                    case 2:
                        backend.SimulateIdPress(GlobalHotkeyService.GetHotkeyId((HotkeyAction)rng.Next(4)));
                        break;
                    default:
                        service.UnregisterAll();
                        break;
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        int registered = service.Snapshot.Entries.Count(e => e.IsRegistered);
        Assert.Equal(registered, backend.ActiveCount);
        Assert.Equal(0, handlerErrors);

        service.Dispose();
        Assert.Equal(0, backend.ActiveCount);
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
        private readonly ConcurrentDictionary<int, (uint Modifiers, uint VirtualKey)> active = new();
        private readonly ConcurrentDictionary<(uint Modifiers, uint VirtualKey), int> blocked = new();
        private int registerCallCount;
        private int unregisterCallCount;

        public event Action<int>? HotkeyPressed;

        public IReadOnlyDictionary<int, (uint Modifiers, uint VirtualKey)> ActiveRegistrations => active;

        public int ActiveCount => active.Count;

        public int RegisterCallCount => Volatile.Read(ref registerCallCount);

        public int UnregisterCallCount => Volatile.Read(ref unregisterCallCount);

        public bool ThrowOnRegister { get; set; }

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
            blocked.TryRemove((mods, vk), out _);
        }

        public bool TryRegister(int id, uint modifiers, uint virtualKey, out int errorCode)
        {
            Interlocked.Increment(ref registerCallCount);
            if (ThrowOnRegister)
            {
                throw new InvalidOperationException("Simulated backend failure.");
            }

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
            Interlocked.Increment(ref unregisterCallCount);
            return active.TryRemove(id, out _);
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

    private sealed class BlockingRegisterBackend(ManualResetEventSlim enteredRegister, ManualResetEventSlim releaseRegister) : IHotkeyBackend
    {
        public event Action<int>? HotkeyPressed;

        public bool BlockNextRegister { get; set; }

        public bool TryRegister(int id, uint modifiers, uint virtualKey, out int errorCode)
        {
            if (BlockNextRegister)
            {
                enteredRegister.Set();
                if (!releaseRegister.Wait(TimeSpan.FromSeconds(5)))
                {
                    errorCode = -1;
                    return false;
                }
            }

            errorCode = 0;
            return true;
        }

        public bool Unregister(int id) => true;

        public void SimulateIdPress(int id) => HotkeyPressed?.Invoke(id);

        public void Dispose()
        {
        }
    }

    private sealed class RecordingCommandTarget : IHotkeyCommandTarget
    {
        private readonly Lock gate = new();
        private readonly List<string> invocations = [];
        private readonly List<int> callerThreadIds = [];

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

        public IReadOnlyList<int> CallerThreadIds
        {
            get
            {
                lock (gate)
                {
                    return [.. callerThreadIds];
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
                callerThreadIds.Add(Environment.CurrentManagedThreadId);
            }

            return ThrowOnCommand ? Task.FromException(new InvalidOperationException("simulated failure")) : Task.CompletedTask;
        }
    }

    private sealed class UiAffineBackend : IHotkeyBackend
    {
        private readonly BlockingCollection<Action> queue = [];
        private readonly Thread ui;
        private readonly ConcurrentDictionary<int, bool> active = new();

        public UiAffineBackend()
        {
            ui = new Thread(() =>
            {
                foreach (Action work in queue.GetConsumingEnumerable())
                {
                    work();
                }
            })
            {
                IsBackground = true,
            };
            ui.Start();
        }

        public event Action<int>? HotkeyPressed
        {
            add { }
            remove { }
        }

        public ManualResetEventSlim EnteredOffThreadMarshal { get; } = new(false);

        public int ActiveCount => active.Count;

        public void Post(Action action) => queue.Add(action);

        public void RunOnUi(Action action)
        {
            using var done = new ManualResetEventSlim(false);
            queue.Add(() =>
            {
                action();
                done.Set();
            });
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        }

        public T InvokeOnOwner<T>(Func<T> work)
        {
            if (Thread.CurrentThread == ui)
            {
                return work();
            }

            EnteredOffThreadMarshal.Set();
            T result = default!;
            Exception? error = null;
            using var done = new ManualResetEventSlim(false);
            queue.Add(() =>
            {
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    done.Set();
                }
            });

            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            if (error is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }

            return result;
        }

        public bool TryRegister(int id, uint modifiers, uint virtualKey, out int errorCode)
        {
            errorCode = 0;
            return InvokeOnOwner(() => active.TryAdd(id, true));
        }

        public bool Unregister(int id) => InvokeOnOwner(() => active.TryRemove(id, out _));

        public void Dispose()
        {
            queue.CompleteAdding();
            ui.Join(TimeSpan.FromSeconds(5));
            queue.Dispose();
            EnteredOffThreadMarshal.Dispose();
        }
    }

    private sealed class HangingPauseTarget(TaskCompletionSource overlayDone) : IHotkeyCommandTarget
    {
        private int overlayToggles;

        public int OverlayToggles => Volatile.Read(ref overlayToggles);

        public Task ToggleOverlayAsync()
        {
            Interlocked.Increment(ref overlayToggles);
            overlayDone.TrySetResult();
            return Task.CompletedTask;
        }

        public Task ToggleLockAsync() => Task.CompletedTask;

        public Task CycleModeAsync() => Task.CompletedTask;

        public Task TogglePauseAsync() => new TaskCompletionSource().Task;
    }
}
