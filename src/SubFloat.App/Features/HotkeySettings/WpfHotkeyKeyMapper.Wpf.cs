using System.Windows.Input;
using SubFloat.App.Features.Hotkeys;
using SubFloat.Core.Hotkeys;

namespace SubFloat.App.Features.HotkeyPreferences;

/// <summary>Maps WPF keyboard events to platform-independent <see cref="HotkeyModifiers"/> and <see cref="HotkeyKey"/>.</summary>
internal static class WpfHotkeyKeyMapper
{
    public static (HotkeyModifiers Modifiers, HotkeyKey Key, bool IsModifierKey) Map(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        Key rawKey = e.Key == Key.System ? e.SystemKey : e.Key;
        HotkeyModifiers modifiers = ReadCurrentModifiers(rawKey, isKeyDown: true);

        if (IsModifierKey(rawKey))
        {
            return (modifiers, HotkeyKey.None, true);
        }

        if (rawKey is Key.DeadCharProcessed or Key.ImeProcessed or Key.None)
        {
            return (modifiers, HotkeyKey.None, false);
        }

        int virtualKey = KeyInterop.VirtualKeyFromKey(rawKey);
        if (virtualKey > 0 && VirtualKeyMapper.TryFromVirtualKey((uint)virtualKey, out HotkeyKey mapped))
        {
            return (modifiers, mapped, false);
        }

        return (modifiers, HotkeyKey.None, false);
    }

    public static HotkeyModifiers ReadCurrentModifiers(Key? eventKey = null, bool isKeyDown = false)
    {
        ModifierKeys wpfMods = Keyboard.Modifiers;
        HotkeyModifiers result = HotkeyModifiers.None;

        if ((wpfMods & ModifierKeys.Control) != 0)
        {
            result |= HotkeyModifiers.Control;
        }

        if ((wpfMods & ModifierKeys.Alt) != 0)
        {
            result |= HotkeyModifiers.Alt;
        }

        if ((wpfMods & ModifierKeys.Shift) != 0)
        {
            result |= HotkeyModifiers.Shift;
        }

        if ((wpfMods & ModifierKeys.Windows) != 0
            || Keyboard.IsKeyDown(Key.LWin)
            || Keyboard.IsKeyDown(Key.RWin))
        {
            result |= HotkeyModifiers.Win;
        }

        if (isKeyDown && eventKey is { } k)
        {
            result |= ModifierFlagForKey(k);
        }

        return result;
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl
        or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift
        or Key.LWin or Key.RWin;

    private static HotkeyModifiers ModifierFlagForKey(Key key) => key switch
    {
        Key.LeftCtrl or Key.RightCtrl => HotkeyModifiers.Control,
        Key.LeftAlt or Key.RightAlt => HotkeyModifiers.Alt,
        Key.LeftShift or Key.RightShift => HotkeyModifiers.Shift,
        Key.LWin or Key.RWin => HotkeyModifiers.Win,
        _ => HotkeyModifiers.None,
    };
}
