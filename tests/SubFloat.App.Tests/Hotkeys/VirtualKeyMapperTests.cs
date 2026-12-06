using SubFloat.App.Features.Hotkeys;
using SubFloat.Core.Hotkeys;
using Xunit;

namespace SubFloat.App.Tests.Hotkeys;

public sealed class VirtualKeyMapperTests
{
    [Fact]
    public void Every_defined_hotkey_key_maps_to_a_unique_nonzero_virtual_key_and_round_trips()
    {
        var seenVirtualKeys = new Dictionary<uint, HotkeyKey>();

        foreach (HotkeyKey key in Enum.GetValues<HotkeyKey>())
        {
            if (key == HotkeyKey.None)
            {
                continue;
            }

            Assert.True(VirtualKeyMapper.TryToVirtualKey(key, out uint vk), $"Missing virtual-key mapping for {key}.");
            Assert.NotEqual(0u, vk);
            Assert.True(seenVirtualKeys.TryAdd(vk, key), $"Virtual key 0x{vk:X2} mapped twice: {seenVirtualKeys.GetValueOrDefault(vk)} and {key}.");

            Assert.True(VirtualKeyMapper.TryFromVirtualKey(vk, out HotkeyKey roundTrip), $"Missing reverse mapping for 0x{vk:X2} ({key}).");
            Assert.Equal(key, roundTrip);
        }

        Assert.True(seenVirtualKeys.Count >= 100);
    }

    [Fact]
    public void None_and_undefined_keys_are_rejected()
    {
        Assert.False(VirtualKeyMapper.TryToVirtualKey(HotkeyKey.None, out uint vkNone));
        Assert.Equal(0u, vkNone);

        Assert.False(VirtualKeyMapper.TryToVirtualKey((HotkeyKey)9999, out uint vkInvalid));
        Assert.Equal(0u, vkInvalid);

        Assert.False(VirtualKeyMapper.TryFromVirtualKey(0u, out HotkeyKey keyZero));
        Assert.Equal(HotkeyKey.None, keyZero);

        Assert.False(VirtualKeyMapper.TryFromVirtualKey(0xFFu, out HotkeyKey keyUnknown));
        Assert.Equal(HotkeyKey.None, keyUnknown);
    }

    [Theory]
    [InlineData(HotkeyKey.A, 0x41u)]
    [InlineData(HotkeyKey.C, 0x43u)]
    [InlineData(HotkeyKey.L, 0x4Cu)]
    [InlineData(HotkeyKey.M, 0x4Du)]
    [InlineData(HotkeyKey.P, 0x50u)]
    [InlineData(HotkeyKey.Z, 0x5Au)]
    [InlineData(HotkeyKey.D0, 0x30u)]
    [InlineData(HotkeyKey.D9, 0x39u)]
    [InlineData(HotkeyKey.F1, 0x70u)]
    [InlineData(HotkeyKey.F12, 0x7Bu)]
    [InlineData(HotkeyKey.F24, 0x87u)]
    [InlineData(HotkeyKey.NumPad0, 0x60u)]
    [InlineData(HotkeyKey.NumPad9, 0x69u)]
    [InlineData(HotkeyKey.NumPadMultiply, 0x6Au)]
    [InlineData(HotkeyKey.NumPadAdd, 0x6Bu)]
    [InlineData(HotkeyKey.NumPadSubtract, 0x6Du)]
    [InlineData(HotkeyKey.NumPadDecimal, 0x6Eu)]
    [InlineData(HotkeyKey.NumPadDivide, 0x6Fu)]
    [InlineData(HotkeyKey.Space, 0x20u)]
    [InlineData(HotkeyKey.Enter, 0x0Du)]
    [InlineData(HotkeyKey.Escape, 0x1Bu)]
    [InlineData(HotkeyKey.Tab, 0x09u)]
    [InlineData(HotkeyKey.Backspace, 0x08u)]
    [InlineData(HotkeyKey.Delete, 0x2Eu)]
    [InlineData(HotkeyKey.PrintScreen, 0x2Cu)]
    [InlineData(HotkeyKey.Semicolon, 0xBAu)]
    [InlineData(HotkeyKey.Equals, 0xBBu)]
    [InlineData(HotkeyKey.Comma, 0xBCu)]
    [InlineData(HotkeyKey.Minus, 0xBDu)]
    [InlineData(HotkeyKey.Period, 0xBEu)]
    [InlineData(HotkeyKey.Slash, 0xBFu)]
    [InlineData(HotkeyKey.Backtick, 0xC0u)]
    [InlineData(HotkeyKey.LeftBracket, 0xDBu)]
    [InlineData(HotkeyKey.Backslash, 0xDCu)]
    [InlineData(HotkeyKey.RightBracket, 0xDDu)]
    [InlineData(HotkeyKey.Quote, 0xDEu)]
    [InlineData(HotkeyKey.VolumeMute, 0xADu)]
    [InlineData(HotkeyKey.VolumeDown, 0xAEu)]
    [InlineData(HotkeyKey.VolumeUp, 0xAFu)]
    [InlineData(HotkeyKey.MediaNextTrack, 0xB0u)]
    [InlineData(HotkeyKey.MediaPreviousTrack, 0xB1u)]
    [InlineData(HotkeyKey.MediaStop, 0xB2u)]
    [InlineData(HotkeyKey.MediaPlayPause, 0xB3u)]
    public void Spot_checks_canonical_win32_virtual_key_codes(HotkeyKey key, uint expectedVk)
    {
        Assert.True(VirtualKeyMapper.TryToVirtualKey(key, out uint vk));
        Assert.Equal(expectedVk, vk);
    }

    [Theory]
    [InlineData(HotkeyModifiers.None, HotkeyWin32Constants.ModNoRepeat)]
    [InlineData(HotkeyModifiers.Control, HotkeyWin32Constants.ModControl | HotkeyWin32Constants.ModNoRepeat)]
    [InlineData(HotkeyModifiers.Alt, HotkeyWin32Constants.ModAlt | HotkeyWin32Constants.ModNoRepeat)]
    [InlineData(HotkeyModifiers.Shift, HotkeyWin32Constants.ModShift | HotkeyWin32Constants.ModNoRepeat)]
    [InlineData(HotkeyModifiers.Win, HotkeyWin32Constants.ModWin | HotkeyWin32Constants.ModNoRepeat)]
    [InlineData(
        HotkeyModifiers.Control | HotkeyModifiers.Alt,
        HotkeyWin32Constants.ModControl | HotkeyWin32Constants.ModAlt | HotkeyWin32Constants.ModNoRepeat)]
    [InlineData(
        HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win,
        HotkeyWin32Constants.ModControl | HotkeyWin32Constants.ModAlt | HotkeyWin32Constants.ModShift | HotkeyWin32Constants.ModWin | HotkeyWin32Constants.ModNoRepeat)]
    public void Modifier_mapping_always_includes_mod_norepeat(HotkeyModifiers modifiers, uint expectedWin32Modifiers)
    {
        uint actual = VirtualKeyMapper.ToWin32Modifiers(modifiers);
        Assert.Equal(expectedWin32Modifiers, actual);
        Assert.NotEqual(0u, actual & HotkeyWin32Constants.ModNoRepeat);
    }
}
