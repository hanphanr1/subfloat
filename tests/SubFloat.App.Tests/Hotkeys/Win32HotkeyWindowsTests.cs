using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Hotkeys;

/// <summary>
/// Windows STA runtime verification for <see cref="Win32HotkeyBackend"/> and <see cref="HotkeysModule"/>:
/// message-only window lifecycle, WM_HOTKEY message injection, MOD_NOREPEAT registration, and headless safety.
/// </summary>
public sealed class Win32HotkeyWindowsTests : IDisposable
{
    private static readonly TimeSpan StaTimeout = TimeSpan.FromSeconds(15);
    private readonly TestTempDirectory temp = new();

    public void Dispose() => temp.Dispose();

    [Fact]
    public void Win32_backend_dispatches_wm_hotkey_message_injection_and_cleans_up_on_dispose()
    {
        RunOnSta(() =>
        {
            using var backend = new Win32HotkeyBackend();
            Assert.False(backend.HasWindow);

            using var service = new GlobalHotkeyService(backend);
            List<HotkeyAction> triggered = [];
            service.ActionTriggered += triggered.Add;

            // Use an unlikely high function key combo so CI runners do not reject registration.
            var gesture = new HotkeyGesture(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, HotkeyKey.F23);
            HotkeyRegistrationSnapshot snap = service.Rebind(HotkeyAction.ToggleLock, gesture);

            Assert.True(backend.HasWindow);
            Assert.Equal(HotkeyRegistrationStatus.Registered, snap.GetEntry(HotkeyAction.ToggleLock).Status);

            bool handled = false;
            int expectedId = GlobalHotkeyService.GetHotkeyId(HotkeyAction.ToggleLock);
            backend.ProcessWindowMessage(IntPtr.Zero, HotkeyWin32Constants.WmHotkey, new IntPtr(expectedId), IntPtr.Zero, ref handled);
            Assert.True(handled);
            Assert.Equal([HotkeyAction.ToggleLock], triggered);

            // Unrelated message is ignored.
            bool otherHandled = false;
            backend.ProcessWindowMessage(IntPtr.Zero, 0x0001, new IntPtr(expectedId), IntPtr.Zero, ref otherHandled);
            Assert.False(otherHandled);
            Assert.Single(triggered);

            // Duplicate registration on the same OS desktop from a second backend reports ConflictTaken (1409).
            using var secondBackend = new Win32HotkeyBackend();
            using var secondService = new GlobalHotkeyService(secondBackend);
            HotkeyRegistrationSnapshot conflictSnap = secondService.Rebind(HotkeyAction.ToggleLock, gesture);
            HotkeyRegistrationEntry conflict = conflictSnap.GetEntry(HotkeyAction.ToggleLock);
            Assert.Equal(HotkeyRegistrationStatus.ConflictTaken, conflict.Status);
            Assert.Equal(HotkeyFixAction.ChangeHotkey, conflict.Fix);
            Assert.Equal(HotkeyWin32Constants.ErrorHotkeyAlreadyRegistered, conflict.Win32ErrorCode);

            // After first service disposes, the OS releases the hotkey and second service can register it cleanly.
            service.Dispose();
            HotkeyRegistrationSnapshot recovered = secondService.Rebind(HotkeyAction.ToggleLock, gesture);
            Assert.Equal(HotkeyRegistrationStatus.Registered, recovered.GetEntry(HotkeyAction.ToggleLock).Status);
        });
    }

    [Fact]
    public async Task Hotkeys_module_resolves_and_starts_headlessly_without_creating_a_win32_window()
    {
        var context = new AppLaunchContext(CommandLineOptions.Default, AppPaths.Resolve(temp.Path, temp.Combine("data")), "0.0.0-test");
        AppHost host = AppHost.Build(context, FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly), s => s.AddHeadlessShellServices(context.Version));

        var backend = Assert.IsType<Win32HotkeyBackend>(host.Services.GetService(typeof(IHotkeyBackend)));
        var service = Assert.IsAssignableFrom<IGlobalHotkeyService>(host.Services.GetService(typeof(IGlobalHotkeyService)));
        Assert.False(backend.HasWindow);
        Assert.False(service.Snapshot.HasConflicts);

        await host.StartAsync(TestContext.Current.CancellationToken);
        Assert.False(backend.HasWindow);
        Assert.True(await host.StopAsync(StaTimeout));
    }

    [Fact]
    public async Task Win32_backend_rejects_window_creation_on_thread_pool_without_ui_dispatcher()
    {
        using var backend = new Win32HotkeyBackend(ownerDispatcher: null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(
            () => backend.TryRegister(0x1000, HotkeyWin32Constants.ModControl | HotkeyWin32Constants.ModNoRepeat, 0x43, out _),
            TestContext.Current.CancellationToken));
        Assert.False(backend.HasWindow);
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(StaTimeout), "WPF STA test thread timed out.");
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
