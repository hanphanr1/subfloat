using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace SubFloat.App.Features.Hotkeys;

/// <summary>
/// Win32 global hotkey backend hosted on a hidden message-only <see cref="HwndSource"/> (<c>HWND_MESSAGE</c>).
/// Lazy: creates no window until the first <see cref="TryRegister"/> call, so DI validation and <c>--self-test</c>
/// stay completely window-free. UI-thread affine: <see cref="InvokeOnOwner{T}"/> marshals cross-thread mutations onto
/// the WPF UI <see cref="Dispatcher"/> BEFORE any service lock is taken, and refuses to create a dead window on a
/// thread-pool/MTA thread without a message pump.
/// </summary>
public sealed class Win32HotkeyBackend : IHotkeyBackend
{
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly Lock gate = new();
    private readonly HashSet<int> registeredIds = [];
    private HwndSource? source;
    private Dispatcher? ownerDispatcher;
    private IntPtr hwnd;
    private bool disposed;

    public Win32HotkeyBackend(Dispatcher? ownerDispatcher = null)
    {
        this.ownerDispatcher = ownerDispatcher ?? Application.Current?.Dispatcher;
    }

    public event Action<int>? HotkeyPressed;

    /// <summary>True once the hidden message-only window has been created and not yet disposed.</summary>
    public bool HasWindow
    {
        get
        {
            lock (gate)
            {
                return source is not null && !disposed;
            }
        }
    }

    public T InvokeOnOwner<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);

        Dispatcher? dispatcher = ResolveTargetDispatcher();
        if (dispatcher is not null
            && !dispatcher.CheckAccess()
            && !dispatcher.HasShutdownStarted
            && !dispatcher.HasShutdownFinished)
        {
            try
            {
                return dispatcher.Invoke(work);
            }
            catch (TaskCanceledException)
            {
                // Dispatcher shut down concurrently; fall through directly.
            }
        }

        return work();
    }

    public bool TryRegister(int id, uint modifiers, uint virtualKey, out int errorCode)
    {
        Dispatcher? dispatcher = ResolveTargetDispatcher();
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                errorCode = 0;
                return false;
            }

            int capturedError = 0;
            bool capturedOk = false;
            dispatcher.Invoke(() => capturedOk = TryRegisterOnUiThread(id, modifiers, virtualKey, out capturedError));
            errorCode = capturedError;
            return capturedOk;
        }

        return TryRegisterOnUiThread(id, modifiers, virtualKey, out errorCode);
    }

    public bool Unregister(int id)
    {
        Dispatcher? dispatcher = ResolveTargetDispatcher();
        if (dispatcher is not null && !dispatcher.CheckAccess() && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            return dispatcher.Invoke(() => UnregisterCore(id));
        }

        return UnregisterCore(id);
    }

    public void Dispose()
    {
        Dispatcher? dispatcher = ResolveTargetDispatcher();
        if (dispatcher is not null && !dispatcher.CheckAccess() && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            try
            {
                dispatcher.Invoke(DisposeCore);
                return;
            }
            catch (TaskCanceledException)
            {
                // Dispatcher shut down concurrently; fall through to direct cleanup.
            }
        }

        DisposeCore();
    }

    /// <summary>
    /// Handles a window message from the <see cref="HwndSource"/> hook. Exposed internally for deterministic
    /// message-injection unit tests without needing real keyboard input.
    /// </summary>
    internal IntPtr ProcessWindowMessage(IntPtr windowHandle, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        _ = windowHandle;
        _ = lParam;

        if (msg == HotkeyWin32Constants.WmHotkey)
        {
            handled = true;
            int id = unchecked((int)wParam.ToInt64());
            HotkeyPressed?.Invoke(id);
        }

        return IntPtr.Zero;
    }

    private bool TryRegisterOnUiThread(int id, uint modifiers, uint virtualKey, out int errorCode)
    {
        IntPtr handle;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            EnsureWindowLocked();
            handle = hwnd;
        }

        if (RegisterHotKey(handle, id, modifiers, virtualKey))
        {
            lock (gate)
            {
                if (!disposed)
                {
                    registeredIds.Add(id);
                }
            }

            errorCode = 0;
            return true;
        }

        errorCode = Marshal.GetLastWin32Error();
        return false;
    }

    private bool UnregisterCore(int id)
    {
        IntPtr handle;
        lock (gate)
        {
            registeredIds.Remove(id);
            handle = hwnd;
        }

        return handle != IntPtr.Zero && UnregisterHotKey(handle, id);
    }

    private void DisposeCore()
    {
        HwndSource? toDispose;
        IntPtr handle;
        int[] ids;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            ids = [.. registeredIds];
            registeredIds.Clear();
            handle = hwnd;
            hwnd = IntPtr.Zero;
            toDispose = source;
            source = null;
        }

        if (handle != IntPtr.Zero)
        {
            foreach (int id in ids)
            {
                _ = UnregisterHotKey(handle, id);
            }
        }

        if (toDispose is not null)
        {
            try
            {
                toDispose.RemoveHook(ProcessWindowMessage);
                toDispose.Dispose();
            }
            catch (InvalidOperationException)
            {
                // Dispatcher already torn down during process exit.
            }
        }
    }

    private void EnsureWindowLocked()
    {
        if (source is not null)
        {
            return;
        }

        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA || Thread.CurrentThread.IsThreadPoolThread)
        {
            throw new InvalidOperationException(
                "Win32HotkeyBackend requires a WPF UI dispatcher or dedicated STA thread with a message pump.");
        }

        var parameters = new HwndSourceParameters("SubFloat.Hotkeys")
        {
            ParentWindow = HwndMessage,
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
        };

        var created = new HwndSource(parameters);
        created.AddHook(ProcessWindowMessage);
        source = created;
        hwnd = created.Handle;
        ownerDispatcher = created.Dispatcher;
    }

    private Dispatcher? ResolveTargetDispatcher()
    {
        lock (gate)
        {
            ownerDispatcher ??= Application.Current?.Dispatcher;
            return ownerDispatcher;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
