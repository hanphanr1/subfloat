using System.Globalization;
using SubFloat.Core.Hotkeys;
using Xunit;

namespace SubFloat.Core.Tests.Hotkeys;

public sealed class HotkeyGestureTests
{
    [Theory]
    [InlineData("Ctrl+Alt+C", HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.C, "Ctrl+Alt+C")]
    [InlineData("ctrl+alt+c", HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.C, "Ctrl+Alt+C")]
    [InlineData("Alt+Ctrl+C", HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.C, "Ctrl+Alt+C")]
    [InlineData("Shift+Win+Alt+Ctrl+Z", HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win, HotkeyKey.Z, "Ctrl+Alt+Shift+Win+Z")]
    [InlineData("  control + windows + shift + k ", HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.Win, HotkeyKey.K, "Ctrl+Shift+Win+K")]
    [InlineData("Ctrl+Alt+0", HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.D0, "Ctrl+Alt+0")]
    [InlineData("Ctrl+Alt+D9", HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.D9, "Ctrl+Alt+9")]
    [InlineData("F1", HotkeyModifiers.None, HotkeyKey.F1, "F1")]
    [InlineData("F12", HotkeyModifiers.None, HotkeyKey.F12, "F12")]
    [InlineData("F13", HotkeyModifiers.None, HotkeyKey.F13, "F13")]
    [InlineData("F24", HotkeyModifiers.None, HotkeyKey.F24, "F24")]
    [InlineData("Shift+F5", HotkeyModifiers.Shift, HotkeyKey.F5, "Shift+F5")]
    [InlineData("Ctrl+F12", HotkeyModifiers.Control, HotkeyKey.F12, "Ctrl+F12")]
    [InlineData("Ctrl+Alt+F24", HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.F24, "Ctrl+Alt+F24")]
    [InlineData("ctrl+numpad5", HotkeyModifiers.Control, HotkeyKey.NumPad5, "Ctrl+NumPad5")]
    [InlineData("Ctrl+Num9", HotkeyModifiers.Control, HotkeyKey.NumPad9, "Ctrl+NumPad9")]
    [InlineData("Ctrl+NumPadAdd", HotkeyModifiers.Control, HotkeyKey.NumPadAdd, "Ctrl+NumPadAdd")]
    [InlineData("Ctrl+Add", HotkeyModifiers.Control, HotkeyKey.NumPadAdd, "Ctrl+NumPadAdd")]
    [InlineData("Ctrl+NumSubtract", HotkeyModifiers.Control, HotkeyKey.NumPadSubtract, "Ctrl+NumPadSubtract")]
    [InlineData("Ctrl+Multiply", HotkeyModifiers.Control, HotkeyKey.NumPadMultiply, "Ctrl+NumPadMultiply")]
    [InlineData("Ctrl+Divide", HotkeyModifiers.Control, HotkeyKey.NumPadDivide, "Ctrl+NumPadDivide")]
    [InlineData("Ctrl+Decimal", HotkeyModifiers.Control, HotkeyKey.NumPadDecimal, "Ctrl+NumPadDecimal")]
    [InlineData("Ctrl+Spacebar", HotkeyModifiers.Control, HotkeyKey.Space, "Ctrl+Space")]
    [InlineData("Ctrl+Return", HotkeyModifiers.Control, HotkeyKey.Enter, "Ctrl+Enter")]
    [InlineData("Ctrl+PgUp", HotkeyModifiers.Control, HotkeyKey.PageUp, "Ctrl+PageUp")]
    [InlineData("Ctrl+PgDn", HotkeyModifiers.Control, HotkeyKey.PageDown, "Ctrl+PageDown")]
    [InlineData("Ctrl+PrtSc", HotkeyModifiers.Control, HotkeyKey.PrintScreen, "Ctrl+PrintScreen")]
    [InlineData("Ctrl+Break", HotkeyModifiers.Control, HotkeyKey.Pause, "Ctrl+Pause")]
    [InlineData("Ctrl+UpArrow", HotkeyModifiers.Control, HotkeyKey.Up, "Ctrl+Up")]
    [InlineData("Ctrl+OemMinus", HotkeyModifiers.Control, HotkeyKey.Minus, "Ctrl+Minus")]
    [InlineData("Ctrl+-", HotkeyModifiers.Control, HotkeyKey.Minus, "Ctrl+Minus")]
    [InlineData("Ctrl+=", HotkeyModifiers.Control, HotkeyKey.Equals, "Ctrl+Equals")]
    [InlineData("Ctrl+[", HotkeyModifiers.Control, HotkeyKey.LeftBracket, "Ctrl+LeftBracket")]
    [InlineData("Ctrl+]", HotkeyModifiers.Control, HotkeyKey.RightBracket, "Ctrl+RightBracket")]
    [InlineData("Ctrl+;", HotkeyModifiers.Control, HotkeyKey.Semicolon, "Ctrl+Semicolon")]
    [InlineData("Ctrl+'", HotkeyModifiers.Control, HotkeyKey.Quote, "Ctrl+Quote")]
    [InlineData("Ctrl+,", HotkeyModifiers.Control, HotkeyKey.Comma, "Ctrl+Comma")]
    [InlineData("Ctrl+.", HotkeyModifiers.Control, HotkeyKey.Period, "Ctrl+Period")]
    [InlineData("Ctrl+/", HotkeyModifiers.Control, HotkeyKey.Slash, "Ctrl+Slash")]
    [InlineData("Ctrl+\\", HotkeyModifiers.Control, HotkeyKey.Backslash, "Ctrl+Backslash")]
    [InlineData("Ctrl+`", HotkeyModifiers.Control, HotkeyKey.Backtick, "Ctrl+Backtick")]
    [InlineData("Ctrl+Plus", HotkeyModifiers.Control, HotkeyKey.Equals, "Ctrl+Equals")]
    [InlineData("Ctrl+Dot", HotkeyModifiers.Control, HotkeyKey.Period, "Ctrl+Period")]
    [InlineData("Ctrl+Tilde", HotkeyModifiers.Control, HotkeyKey.Backtick, "Ctrl+Backtick")]
    [InlineData("Ctrl+Win+K", HotkeyModifiers.Control | HotkeyModifiers.Win, HotkeyKey.K, "Ctrl+Win+K")]
    [InlineData("Alt+Win+V", HotkeyModifiers.Alt | HotkeyModifiers.Win, HotkeyKey.V, "Alt+Win+V")]
    [InlineData("MediaPlayPause", HotkeyModifiers.None, HotkeyKey.MediaPlayPause, "MediaPlayPause")]
    [InlineData("Shift+MediaNextTrack", HotkeyModifiers.Shift, HotkeyKey.MediaNextTrack, "Shift+MediaNextTrack")]
    [InlineData("Ctrl+MediaPlayPause", HotkeyModifiers.Control, HotkeyKey.MediaPlayPause, "Ctrl+MediaPlayPause")]
    public void Parse_normalises_modifiers_and_round_trips(
        string input,
        HotkeyModifiers expectedModifiers,
        HotkeyKey expectedKey,
        string expectedFormatted)
    {
        Assert.True(HotkeyGesture.TryParse(input, out HotkeyGesture parsed, out HotkeyParseError error));
        Assert.Equal(HotkeyParseError.None, error);
        Assert.Equal(expectedModifiers, parsed.Modifiers);
        Assert.Equal(expectedKey, parsed.Key);
        Assert.False(parsed.IsEmpty);
        Assert.Equal(expectedFormatted, parsed.ToString());

        HotkeyGesture reparsed = HotkeyGesture.Parse(parsed.ToString());
        Assert.Equal(parsed, reparsed);
    }

    [Fact]
    public void Function_keys_f1_to_f24_and_media_keys_are_allowed_without_modifiers()
    {
        for (int i = 1; i <= 24; i++)
        {
            string text = $"F{i}";
            Assert.True(HotkeyGesture.TryParse(text, out HotkeyGesture gesture, out HotkeyParseError error));
            Assert.Equal(HotkeyParseError.None, error);
            Assert.Equal(HotkeyModifiers.None, gesture.Modifiers);
            Assert.Equal(text, gesture.ToString());
            Assert.Equal(gesture, HotkeyGesture.Parse(gesture.ToString()));
        }

        HotkeyKey[] mediaKeys =
        [
            HotkeyKey.MediaPlayPause,
            HotkeyKey.MediaStop,
            HotkeyKey.MediaNextTrack,
            HotkeyKey.MediaPreviousTrack,
            HotkeyKey.VolumeMute,
            HotkeyKey.VolumeDown,
            HotkeyKey.VolumeUp,
        ];

        foreach (HotkeyKey key in mediaKeys)
        {
            Assert.True(HotkeyGesture.TryCreate(HotkeyModifiers.None, key, out HotkeyGesture gesture, out HotkeyParseError error));
            Assert.Equal(HotkeyParseError.None, error);
            Assert.Equal(gesture, HotkeyGesture.Parse(gesture.ToString()));
        }
    }

    [Theory]
    [InlineData("A")]
    [InlineData("Z")]
    [InlineData("Shift+A")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("Shift+5")]
    [InlineData("Space")]
    [InlineData("Shift+Space")]
    [InlineData("Enter")]
    [InlineData("Tab")]
    [InlineData("Backspace")]
    [InlineData("Escape")]
    [InlineData("Delete")]
    [InlineData("Insert")]
    [InlineData("Shift+Insert")]
    [InlineData("Home")]
    [InlineData("End")]
    [InlineData("PageUp")]
    [InlineData("PageDown")]
    [InlineData("Up")]
    [InlineData("Down")]
    [InlineData("Left")]
    [InlineData("Right")]
    [InlineData("PrintScreen")]
    [InlineData("Pause")]
    [InlineData("CapsLock")]
    [InlineData("NumLock")]
    [InlineData("ScrollLock")]
    [InlineData("Minus")]
    [InlineData("Equals")]
    [InlineData("Period")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData("Shift+Slash")]
    [InlineData("NumPad0")]
    [InlineData("Shift+NumPad5")]
    [InlineData("NumPadAdd")]
    [InlineData("NumPadDecimal")]
    public void Plain_typing_navigation_punctuation_and_numpad_keys_require_primary_modifier(string input)
    {
        Assert.False(HotkeyGesture.TryParse(input, out HotkeyGesture gesture, out HotkeyParseError error));
        Assert.Equal(HotkeyParseError.RequiresModifier, error);
        Assert.Equal(HotkeyGesture.Empty, gesture);
        Assert.Throws<FormatException>(() => HotkeyGesture.Parse(input));
    }

    [Fact]
    public void All_function_keys_f1_to_f24_round_trip()
    {
        for (int i = 1; i <= 24; i++)
        {
            string text = $"Ctrl+Alt+F{i}";
            HotkeyGesture gesture = HotkeyGesture.Parse(text);
            Assert.Equal(text, gesture.ToString());
            Assert.Equal(gesture, HotkeyGesture.Parse(gesture.ToString()));
        }
    }

    [Fact]
    public void All_numpad_keys_round_trip()
    {
        HotkeyKey[] numpadKeys =
        [
            HotkeyKey.NumPad0,
            HotkeyKey.NumPad1,
            HotkeyKey.NumPad2,
            HotkeyKey.NumPad3,
            HotkeyKey.NumPad4,
            HotkeyKey.NumPad5,
            HotkeyKey.NumPad6,
            HotkeyKey.NumPad7,
            HotkeyKey.NumPad8,
            HotkeyKey.NumPad9,
            HotkeyKey.NumPadAdd,
            HotkeyKey.NumPadSubtract,
            HotkeyKey.NumPadMultiply,
            HotkeyKey.NumPadDivide,
            HotkeyKey.NumPadDecimal,
        ];

        foreach (HotkeyKey key in numpadKeys)
        {
            var gesture = new HotkeyGesture(HotkeyModifiers.Control | HotkeyModifiers.Shift, key);
            string formatted = gesture.ToString();
            Assert.Equal(gesture, HotkeyGesture.Parse(formatted));
            Assert.Equal(formatted, HotkeyGesture.Parse(formatted.ToLowerInvariant()).ToString());
        }
    }

    [Fact]
    public void Every_defined_key_round_trips()
    {
        foreach (HotkeyKey key in Enum.GetValues<HotkeyKey>())
        {
            if (key == HotkeyKey.None)
            {
                continue;
            }

            // Ctrl+Alt+Shift+Win+<key> is never in the OS reserved table, so every key must construct and round-trip.
            HotkeyModifiers modifiers = HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win;
            var gesture = new HotkeyGesture(modifiers, key);
            string formatted = gesture.ToString();
            Assert.NotEmpty(formatted);
            Assert.Equal(gesture, HotkeyGesture.Parse(formatted));
        }
    }

    [Fact]
    public void Parse_and_format_are_culture_invariant_under_turkish_locale()
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var turkish = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentCulture = turkish;
            CultureInfo.CurrentUICulture = turkish;

            HotkeyGesture g1 = HotkeyGesture.Parse("ctrl+alt+i");
            Assert.Equal(HotkeyKey.I, g1.Key);
            Assert.Equal("Ctrl+Alt+I", g1.ToString());

            HotkeyGesture g2 = HotkeyGesture.Parse("ctrl+shift+insert");
            Assert.Equal(HotkeyKey.Insert, g2.Key);
            Assert.Equal("Ctrl+Shift+Insert", g2.ToString());

            Assert.False(HotkeyGesture.TryParse("win+i", out _, out HotkeyParseError reservedError));
            Assert.Equal(HotkeyParseError.Reserved, reservedError);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Theory]
    [InlineData(null, HotkeyParseError.Empty)]
    [InlineData("", HotkeyParseError.Empty)]
    [InlineData("   \t  ", HotkeyParseError.Empty)]
    [InlineData("+", HotkeyParseError.EmptyToken)]
    [InlineData("Ctrl+", HotkeyParseError.EmptyToken)]
    [InlineData("+C", HotkeyParseError.EmptyToken)]
    [InlineData("Ctrl++C", HotkeyParseError.EmptyToken)]
    [InlineData("Ctrl+ +C", HotkeyParseError.EmptyToken)]
    [InlineData("Ctrl", HotkeyParseError.ModifierOnly)]
    [InlineData("Alt", HotkeyParseError.ModifierOnly)]
    [InlineData("Shift", HotkeyParseError.ModifierOnly)]
    [InlineData("Win", HotkeyParseError.ModifierOnly)]
    [InlineData("Ctrl+Alt", HotkeyParseError.ModifierOnly)]
    [InlineData("Ctrl+Alt+Shift+Win", HotkeyParseError.ModifierOnly)]
    [InlineData("Ctrl+Ctrl+C", HotkeyParseError.DuplicateModifier)]
    [InlineData("Ctrl+Control+C", HotkeyParseError.DuplicateModifier)]
    [InlineData("Alt+alt+K", HotkeyParseError.DuplicateModifier)]
    [InlineData("Shift+SHIFT+F2", HotkeyParseError.DuplicateModifier)]
    [InlineData("Win+Windows+K", HotkeyParseError.DuplicateModifier)]
    [InlineData("A+B", HotkeyParseError.MultipleKeys)]
    [InlineData("Ctrl+A+B", HotkeyParseError.MultipleKeys)]
    [InlineData("Ctrl+F1+F2", HotkeyParseError.MultipleKeys)]
    [InlineData("Ctrl+UnknownKey", HotkeyParseError.UnknownToken)]
    [InlineData("Meta+C", HotkeyParseError.UnknownToken)]
    [InlineData("Cmd+C", HotkeyParseError.UnknownToken)]
    [InlineData("F0", HotkeyParseError.UnknownToken)]
    [InlineData("F25", HotkeyParseError.UnknownToken)]
    [InlineData("NumPad10", HotkeyParseError.UnknownToken)]
    [InlineData("Ctrl+C\0", HotkeyParseError.UnknownToken)]
    public void Invalid_inputs_are_rejected_with_expected_error(string? input, HotkeyParseError expectedError)
    {
        Assert.False(HotkeyGesture.TryParse(input, out HotkeyGesture gesture, out HotkeyParseError error));
        Assert.Equal(expectedError, error);
        Assert.Equal(HotkeyGesture.Empty, gesture);

        if (input is not null)
        {
            Assert.Throws<FormatException>(() => HotkeyGesture.Parse(input));
        }
    }

    [Theory]
    [InlineData("Ctrl+Alt+Delete")]
    [InlineData("Ctrl+Alt+Del")]
    [InlineData("Ctrl+Alt+Shift+Delete")]
    [InlineData("Alt+Ctrl+Delete")]
    [InlineData("Win+L")]
    [InlineData("Win+Shift+L")]
    [InlineData("Windows+l")]
    [InlineData("Alt+F4")]
    [InlineData("Ctrl+Shift+Esc")]
    [InlineData("Ctrl+Shift+Escape")]
    [InlineData("Alt+Tab")]
    [InlineData("Alt+Shift+Tab")]
    [InlineData("Ctrl+Alt+Tab")]
    [InlineData("Ctrl+Alt+Shift+Tab")]
    [InlineData("Alt+Escape")]
    [InlineData("Alt+Shift+Escape")]
    [InlineData("Alt+Space")]
    [InlineData("Win+D")]
    [InlineData("Win+E")]
    [InlineData("Win+R")]
    [InlineData("Win+I")]
    [InlineData("Win+Tab")]
    [InlineData("Win+Shift+Tab")]
    [InlineData("Win+Space")]
    [InlineData("Win+Shift+Space")]
    [InlineData("Win+X")]
    [InlineData("Win+V")]
    [InlineData("Win+H")]
    [InlineData("Win+A")]
    [InlineData("Win+N")]
    [InlineData("Win+G")]
    [InlineData("Win+K")]
    [InlineData("Win+P")]
    [InlineData("Win+1")]
    [InlineData("Win+9")]
    [InlineData("Win+Shift+1")]
    [InlineData("Win+.")]
    [InlineData("Win+Period")]
    [InlineData("Win+;")]
    [InlineData("Win+-")]
    [InlineData("Win+Shift+S")]
    [InlineData("Win+Ctrl+L")]
    [InlineData("Win+Ctrl+Shift+L")]
    [InlineData("Win+Ctrl+F4")]
    public void Reserved_system_combinations_are_rejected(string input)
    {
        Assert.False(HotkeyGesture.TryParse(input, out HotkeyGesture gesture, out HotkeyParseError error));
        Assert.Equal(HotkeyParseError.Reserved, error);
        Assert.Equal(HotkeyGesture.Empty, gesture);
        Assert.Throws<FormatException>(() => HotkeyGesture.Parse(input));
    }

    [Fact]
    public void Constructor_and_TryCreate_validate_arguments_and_reserved_combinations()
    {
        Assert.Throws<ArgumentException>(() => new HotkeyGesture(HotkeyModifiers.Control, HotkeyKey.None));
        Assert.Throws<ArgumentException>(() => new HotkeyGesture(HotkeyModifiers.None, HotkeyKey.A));
        Assert.Throws<ArgumentException>(() => new HotkeyGesture(HotkeyModifiers.Shift, HotkeyKey.Space));
        Assert.Throws<ArgumentException>(() => new HotkeyGesture(HotkeyModifiers.Alt, HotkeyKey.F4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HotkeyGesture((HotkeyModifiers)0x80, HotkeyKey.C));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HotkeyGesture(HotkeyModifiers.Control, (HotkeyKey)9999));

        Assert.False(HotkeyGesture.TryCreate(HotkeyModifiers.Control, HotkeyKey.None, out _, out HotkeyParseError modOnly));
        Assert.Equal(HotkeyParseError.ModifierOnly, modOnly);

        Assert.False(HotkeyGesture.TryCreate(HotkeyModifiers.None, HotkeyKey.A, out _, out HotkeyParseError requiresMod));
        Assert.Equal(HotkeyParseError.RequiresModifier, requiresMod);

        Assert.False(HotkeyGesture.TryCreate(HotkeyModifiers.Shift, HotkeyKey.NumPad0, out _, out HotkeyParseError shiftOnly));
        Assert.Equal(HotkeyParseError.RequiresModifier, shiftOnly);

        Assert.False(HotkeyGesture.TryCreate(HotkeyModifiers.Win, HotkeyKey.L, out _, out HotkeyParseError reserved));
        Assert.Equal(HotkeyParseError.Reserved, reserved);

        Assert.False(HotkeyGesture.TryCreate(HotkeyModifiers.Win | HotkeyModifiers.Shift, HotkeyKey.L, out _, out HotkeyParseError winShiftL));
        Assert.Equal(HotkeyParseError.Reserved, winShiftL);

        Assert.False(HotkeyGesture.TryCreate(
            HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift,
            HotkeyKey.Delete,
            out _,
            out HotkeyParseError sasShift));
        Assert.Equal(HotkeyParseError.Reserved, sasShift);

        Assert.True(HotkeyGesture.TryCreate(HotkeyModifiers.None, HotkeyKey.F1, out HotkeyGesture f1, out HotkeyParseError f1Error));
        Assert.Equal(HotkeyParseError.None, f1Error);
        Assert.Equal("F1", f1.ToString());

        Assert.True(HotkeyGesture.TryCreate(HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.C, out HotkeyGesture valid, out HotkeyParseError ok));
        Assert.Equal(HotkeyParseError.None, ok);
        Assert.Equal("Ctrl+Alt+C", valid.ToString());
    }

    [Fact]
    public void Empty_gesture_formats_as_empty_string_and_TryFormat_respects_buffer_size()
    {
        Assert.True(HotkeyGesture.Empty.IsEmpty);
        Assert.Equal(string.Empty, HotkeyGesture.Empty.ToString());

        Span<char> small = stackalloc char[4];
        Assert.True(HotkeyGesture.Empty.TryFormat(small, out int emptyWritten));
        Assert.Equal(0, emptyWritten);

        HotkeyGesture gesture = HotkeyGesture.Parse("Ctrl+Alt+C");
        Assert.False(gesture.TryFormat(small, out int failedWritten));
        Assert.Equal(0, failedWritten);

        Span<char> exact = stackalloc char[10];
        Assert.True(gesture.TryFormat(exact, out int written));
        Assert.Equal("Ctrl+Alt+C", exact[..written].ToString());
    }

    [Fact]
    public void Compare_hash_TryParse_and_TryFormat_allocate_zero_bytes()
    {
        HotkeyGesture a = HotkeyGesture.Parse("Ctrl+Alt+C");
        HotkeyGesture b = HotkeyGesture.Parse("Alt+Ctrl+c");
        HotkeyGesture c = HotkeyGesture.Parse("Ctrl+Alt+L");
        var map = new Dictionary<HotkeyGesture, int> { [a] = 1, [c] = 2 };
        Span<char> formatBuffer = stackalloc char[64];
        ReadOnlySpan<char> inputSpan = "Shift+Alt+Ctrl+NumPad7".AsSpan();

        // Warm up static tables and tiered JIT compilation past tier-up before measuring.
        int accumulator = 0;
        for (int i = 0; i < 1_000; i++)
        {
            accumulator += RunIteration(a, b, c, map, inputSpan, formatBuffer);
        }

        const int rounds = 5;
        long minAllocated = long.MaxValue;
        for (int round = 0; round < rounds; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2_000; i++)
            {
                accumulator += RunIteration(a, b, c, map, inputSpan, formatBuffer);
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated < minAllocated)
            {
                minAllocated = allocated;
            }
        }

        Assert.NotEqual(0, accumulator);
        Assert.Equal(0, minAllocated);

        static int RunIteration(
            HotkeyGesture first,
            HotkeyGesture second,
            HotkeyGesture third,
            Dictionary<HotkeyGesture, int> lookup,
            ReadOnlySpan<char> span,
            Span<char> buffer)
        {
            int acc = 0;
            if (first == second && first != third && first.Equals(second) && first.CompareTo(third) < 0)
            {
                acc ^= first.GetHashCode();
            }

            if (lookup.TryGetValue(second, out int value))
            {
                acc += value;
            }

            if (HotkeyGesture.TryParse(span, out HotkeyGesture parsed)
                && parsed.TryFormat(buffer, out int written))
            {
                acc += written;
            }

            return acc;
        }
    }
}
