using SubFloat.Core.Hotkeys;

namespace SubFloat.App.Features.Hotkeys;

/// <summary>
/// Maps platform-independent <see cref="HotkeyKey"/> and <see cref="HotkeyModifiers"/> values to Win32 virtual-key
/// codes and <c>RegisterHotKey</c> modifier flags. Zero heap allocations.
/// </summary>
public static class VirtualKeyMapper
{
    private static readonly uint[] KeyToVk = BuildKeyToVkTable();
    private static readonly HotkeyKey[] VkToKey = BuildVkToKeyTable(KeyToVk);

    /// <summary>
    /// Converts <paramref name="modifiers"/> to Win32 <c>fsModifiers</c> flags, always setting
    /// <see cref="HotkeyWin32Constants.ModNoRepeat"/> so holding a hotkey never repeat-fires.
    /// </summary>
    public static uint ToWin32Modifiers(HotkeyModifiers modifiers)
    {
        uint flags = HotkeyWin32Constants.ModNoRepeat;
        if ((modifiers & HotkeyModifiers.Alt) != 0)
        {
            flags |= HotkeyWin32Constants.ModAlt;
        }

        if ((modifiers & HotkeyModifiers.Control) != 0)
        {
            flags |= HotkeyWin32Constants.ModControl;
        }

        if ((modifiers & HotkeyModifiers.Shift) != 0)
        {
            flags |= HotkeyWin32Constants.ModShift;
        }

        if ((modifiers & HotkeyModifiers.Win) != 0)
        {
            flags |= HotkeyWin32Constants.ModWin;
        }

        return flags;
    }

    /// <summary>Maps a defined non-empty <see cref="HotkeyKey"/> to its Win32 virtual-key code (<c>VK_*</c>).</summary>
    public static bool TryToVirtualKey(HotkeyKey key, out uint virtualKey)
    {
        int index = (int)key;
        if (key == HotkeyKey.None || index < 0 || index >= KeyToVk.Length)
        {
            virtualKey = 0;
            return false;
        }

        uint vk = KeyToVk[index];
        virtualKey = vk;
        return vk != 0;
    }

    /// <summary>Maps a Win32 virtual-key code back to a <see cref="HotkeyKey"/>.</summary>
    public static bool TryFromVirtualKey(uint virtualKey, out HotkeyKey key)
    {
        if (virtualKey == 0 || virtualKey >= (uint)VkToKey.Length)
        {
            key = HotkeyKey.None;
            return false;
        }

        HotkeyKey mapped = VkToKey[virtualKey];
        key = mapped;
        return mapped != HotkeyKey.None;
    }

    private static uint[] BuildKeyToVkTable()
    {
        HotkeyKey[] all = Enum.GetValues<HotkeyKey>();
        int max = 0;
        for (int i = 0; i < all.Length; i++)
        {
            if ((int)all[i] > max)
            {
                max = (int)all[i];
            }
        }

        uint[] table = new uint[max + 1];

        for (int i = 0; i < 26; i++)
        {
            table[(int)HotkeyKey.A + i] = (uint)(0x41 + i);
        }

        for (int i = 0; i < 10; i++)
        {
            table[(int)HotkeyKey.D0 + i] = (uint)(0x30 + i);
            table[(int)HotkeyKey.NumPad0 + i] = (uint)(0x60 + i);
        }

        for (int i = 0; i < 24; i++)
        {
            table[(int)HotkeyKey.F1 + i] = (uint)(0x70 + i);
        }

        table[(int)HotkeyKey.NumPadMultiply] = 0x6A;
        table[(int)HotkeyKey.NumPadAdd] = 0x6B;
        table[(int)HotkeyKey.NumPadSubtract] = 0x6D;
        table[(int)HotkeyKey.NumPadDecimal] = 0x6E;
        table[(int)HotkeyKey.NumPadDivide] = 0x6F;

        table[(int)HotkeyKey.Backspace] = 0x08;
        table[(int)HotkeyKey.Tab] = 0x09;
        table[(int)HotkeyKey.Enter] = 0x0D;
        table[(int)HotkeyKey.Pause] = 0x13;
        table[(int)HotkeyKey.CapsLock] = 0x14;
        table[(int)HotkeyKey.Escape] = 0x1B;
        table[(int)HotkeyKey.Space] = 0x20;
        table[(int)HotkeyKey.PageUp] = 0x21;
        table[(int)HotkeyKey.PageDown] = 0x22;
        table[(int)HotkeyKey.End] = 0x23;
        table[(int)HotkeyKey.Home] = 0x24;
        table[(int)HotkeyKey.Left] = 0x25;
        table[(int)HotkeyKey.Up] = 0x26;
        table[(int)HotkeyKey.Right] = 0x27;
        table[(int)HotkeyKey.Down] = 0x28;
        table[(int)HotkeyKey.PrintScreen] = 0x2C;
        table[(int)HotkeyKey.Insert] = 0x2D;
        table[(int)HotkeyKey.Delete] = 0x2E;
        table[(int)HotkeyKey.NumLock] = 0x90;
        table[(int)HotkeyKey.ScrollLock] = 0x91;

        table[(int)HotkeyKey.Semicolon] = 0xBA;
        table[(int)HotkeyKey.Equals] = 0xBB;
        table[(int)HotkeyKey.Comma] = 0xBC;
        table[(int)HotkeyKey.Minus] = 0xBD;
        table[(int)HotkeyKey.Period] = 0xBE;
        table[(int)HotkeyKey.Slash] = 0xBF;
        table[(int)HotkeyKey.Backtick] = 0xC0;
        table[(int)HotkeyKey.LeftBracket] = 0xDB;
        table[(int)HotkeyKey.Backslash] = 0xDC;
        table[(int)HotkeyKey.RightBracket] = 0xDD;
        table[(int)HotkeyKey.Quote] = 0xDE;

        table[(int)HotkeyKey.VolumeMute] = 0xAD;
        table[(int)HotkeyKey.VolumeDown] = 0xAE;
        table[(int)HotkeyKey.VolumeUp] = 0xAF;
        table[(int)HotkeyKey.MediaNextTrack] = 0xB0;
        table[(int)HotkeyKey.MediaPreviousTrack] = 0xB1;
        table[(int)HotkeyKey.MediaStop] = 0xB2;
        table[(int)HotkeyKey.MediaPlayPause] = 0xB3;

        return table;
    }

    private static HotkeyKey[] BuildVkToKeyTable(uint[] keyToVk)
    {
        HotkeyKey[] reverse = new HotkeyKey[256];
        for (int i = 1; i < keyToVk.Length; i++)
        {
            uint vk = keyToVk[i];
            if (vk > 0 && vk < (uint)reverse.Length)
            {
                reverse[vk] = (HotkeyKey)i;
            }
        }

        return reverse;
    }
}
