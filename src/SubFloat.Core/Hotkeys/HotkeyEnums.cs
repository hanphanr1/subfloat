namespace SubFloat.Core.Hotkeys;

/// <summary>Modifier flags for a <see cref="HotkeyGesture"/>. Canonical formatting order is Ctrl, Alt, Shift, Win.</summary>
[Flags]
public enum HotkeyModifiers : byte
{
    None = 0,
    Control = 1 << 0,
    Alt = 1 << 1,
    Shift = 1 << 2,
    Win = 1 << 3,
}

/// <summary>Platform-independent primary key identifier for a <see cref="HotkeyGesture"/> (virtual-key mapping lives in the App).</summary>
public enum HotkeyKey : ushort
{
    None = 0,

    // Letters
    A,
    B,
    C,
    D,
    E,
    F,
    G,
    H,
    I,
    J,
    K,
    L,
    M,
    N,
    O,
    P,
    Q,
    R,
    S,
    T,
    U,
    V,
    W,
    X,
    Y,
    Z,

    // Top-row digits (formatted as 0-9; parser also accepts D0-D9)
    D0,
    D1,
    D2,
    D3,
    D4,
    D5,
    D6,
    D7,
    D8,
    D9,

    // Function keys
    F1,
    F2,
    F3,
    F4,
    F5,
    F6,
    F7,
    F8,
    F9,
    F10,
    F11,
    F12,
    F13,
    F14,
    F15,
    F16,
    F17,
    F18,
    F19,
    F20,
    F21,
    F22,
    F23,
    F24,

    // Numpad keys
    NumPad0,
    NumPad1,
    NumPad2,
    NumPad3,
    NumPad4,
    NumPad5,
    NumPad6,
    NumPad7,
    NumPad8,
    NumPad9,
    NumPadAdd,
    NumPadSubtract,
    NumPadMultiply,
    NumPadDivide,
    NumPadDecimal,

    // Named navigation, editing and system keys
    Space,
    Enter,
    Tab,
    Escape,
    Backspace,
    Delete,
    Insert,
    Home,
    End,
    PageUp,
    PageDown,
    Up,
    Down,
    Left,
    Right,
    PrintScreen,
    Pause,
    CapsLock,
    NumLock,
    ScrollLock,

    // Named punctuation / OEM keys
    Minus,
    Equals,
    LeftBracket,
    RightBracket,
    Semicolon,
    Quote,
    Comma,
    Period,
    Slash,
    Backslash,
    Backtick,

    // Media keys
    MediaPlayPause,
    MediaStop,
    MediaNextTrack,
    MediaPreviousTrack,
    VolumeMute,
    VolumeDown,
    VolumeUp,
}

/// <summary>Reason why parsing or constructing a <see cref="HotkeyGesture"/> failed.</summary>
public enum HotkeyParseError
{
    None = 0,
    Empty,
    EmptyToken,
    UnknownToken,
    DuplicateModifier,
    ModifierOnly,
    MultipleKeys,
    RequiresModifier,
    Reserved,
}

/// <summary>Global hotkey actions exposed by SubFloat (SPEC §4.8).</summary>
public enum HotkeyAction
{
    ShowHideCaptions = 0,
    ToggleLock = 1,
    CycleMode = 2,
    PauseResume = 3,
}
