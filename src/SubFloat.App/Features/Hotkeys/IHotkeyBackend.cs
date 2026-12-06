namespace SubFloat.App.Features.Hotkeys;

/// <summary>Win32 constants for global hotkey registration and message dispatch.</summary>
public static class HotkeyWin32Constants
{
    public const int WmHotkey = 0x0312;

    /// <summary>Win32 error returned by <c>RegisterHotKey</c> when another window owns the combination.</summary>
    public const int ErrorHotkeyAlreadyRegistered = 1409;

    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    /// <summary>Prevents key-repeat firing while a hotkey is held down (SPEC / LC-33).</summary>
    public const uint ModNoRepeat = 0x4000;
}

/// <summary>
/// Thin testable abstraction over Win32 <c>RegisterHotKey</c> / <c>UnregisterHotKey</c> and <c>WM_HOTKEY</c>.
/// </summary>
public interface IHotkeyBackend : IDisposable
{
    /// <summary>Raised when <c>WM_HOTKEY</c> arrives for a registered id.</summary>
    event Action<int>? HotkeyPressed;

    /// <summary>
    /// Executes <paramref name="work"/> on the backend's owner thread (e.g. the WPF UI <c>Dispatcher</c>) when
    /// required, BEFORE <see cref="GlobalHotkeyService"/> acquires its mutation lock, so concurrent UI-thread and
    /// background-thread mutations serialize through the owner queue without deadlocking.
    /// </summary>
    T InvokeOnOwner<T>(Func<T> work) => work();

    /// <summary>Registers a global hotkey. Returns <see langword="false"/> with a Win32 error code on failure.</summary>
    bool TryRegister(int id, uint modifiers, uint virtualKey, out int errorCode);

    /// <summary>Releases a previously registered hotkey id.</summary>
    bool Unregister(int id);
}
