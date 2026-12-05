using System.Collections.Frozen;

namespace SubFloat.Core.Hotkeys;

/// <summary>
/// Platform-independent keyboard shortcut represented as a modifier mask plus a primary <see cref="HotkeyKey"/>.
/// </summary>
/// <remarks>
/// Value type (4 bytes; zero allocations on equality, hashing, comparison, span parsing, and span formatting).
/// All parsing and formatting are strictly ordinal and culture-invariant; modifier formatting order is always
/// <c>Ctrl+Alt+Shift+Win+&lt;Key&gt;</c>. Lookup tables are static and fixed-size (bounded to the enum key set and
/// reserved OS shortcuts).
/// </remarks>
public readonly record struct HotkeyGesture : IComparable<HotkeyGesture>, ISpanFormattable
{
    private const HotkeyModifiers AllModifiers =
        HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win;

    private const HotkeyModifiers PrimaryModifiers =
        HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Win;

    // Longest possible canonical string: "Ctrl+Alt+Shift+Win+MediaPreviousTrack" (37 chars).
    private const int MaxFormattedLength = 64;

    /// <summary>
    /// OS-reserved keyboard combinations rejected by <see cref="TryParse(ReadOnlySpan{char}, out HotkeyGesture, out HotkeyParseError)"/>
    /// and <see cref="TryCreate"/>. Every entry documents the system behaviour that makes it unsafe or unregistrable
    /// as an application global hotkey; <see cref="IsReserved"/> also rejects all Win+[Shift]+letter/digit/punctuation
    /// Windows shell shortcuts unless Ctrl or Alt is also held.
    /// </summary>
    private static readonly ReservedCombo[] ReservedCombinations =
    [
        // Windows Secure Attention Sequence (handled by kernel/Winlogon; cannot be intercepted).
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.Delete, HotkeyModifiers.Shift, "Windows Secure Attention Sequence"),
        // Opens Windows Task Manager directly.
        new(HotkeyModifiers.Control | HotkeyModifiers.Shift, HotkeyKey.Escape, HotkeyModifiers.None, "Windows Task Manager"),
        // Closes the active window across all desktop applications.
        new(HotkeyModifiers.Alt, HotkeyKey.F4, HotkeyModifiers.None, "Close active window"),
        // Switches between top-level windows (forward and Shift-reverse).
        new(HotkeyModifiers.Alt, HotkeyKey.Tab, HotkeyModifiers.Shift, "Windows task switcher"),
        // Opens persistent Windows task switcher (forward and Shift-reverse).
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt, HotkeyKey.Tab, HotkeyModifiers.Shift, "Persistent Windows task switcher"),
        // Cycles open windows in Z-order (forward and Shift-reverse).
        new(HotkeyModifiers.Alt, HotkeyKey.Escape, HotkeyModifiers.Shift, "Cycle open windows"),
        // Opens the active window's system menu.
        new(HotkeyModifiers.Alt, HotkeyKey.Space, HotkeyModifiers.None, "Window system menu"),
        // Opens Task View (and Shift variant).
        new(HotkeyModifiers.Win, HotkeyKey.Tab, HotkeyModifiers.Shift, "Open Task View"),
        // Switches keyboard input language / IME (forward and Shift-reverse).
        new(HotkeyModifiers.Win, HotkeyKey.Space, HotkeyModifiers.Shift, "Switch input language"),
        // Toggles Windows built-in Live Captions (and Shift variant).
        new(HotkeyModifiers.Control | HotkeyModifiers.Win, HotkeyKey.L, HotkeyModifiers.Shift, "Windows Live Captions"),
        // Closes the active virtual desktop.
        new(HotkeyModifiers.Control | HotkeyModifiers.Win, HotkeyKey.F4, HotkeyModifiers.None, "Close virtual desktop"),
    ];

    private static readonly string[] CanonicalKeyNames = BuildCanonicalKeyNames();
    private static readonly FrozenDictionary<string, HotkeyKey> KeyLookup = BuildKeyLookup();
    private static readonly FrozenDictionary<string, HotkeyKey>.AlternateLookup<ReadOnlySpan<char>> KeySpanLookup =
        KeyLookup.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>An unbound / empty gesture (<see cref="IsEmpty"/> is <see langword="true"/>).</summary>
    public static HotkeyGesture Empty => default;

    /// <summary>Creates a validated non-empty gesture.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Undefined modifier flags or undefined <paramref name="key"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is <see cref="HotkeyKey.None"/> or the combination is reserved.</exception>
    public HotkeyGesture(HotkeyModifiers modifiers, HotkeyKey key)
    {
        if ((modifiers & ~AllModifiers) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(modifiers), modifiers, "Undefined hotkey modifier flags.");
        }

        if (!IsDefinedKey(key))
        {
            throw new ArgumentOutOfRangeException(nameof(key), key, "Undefined hotkey key.");
        }

        if (key == HotkeyKey.None)
        {
            throw new ArgumentException("A hotkey gesture requires a non-modifier primary key.", nameof(key));
        }

        if (!AllowsUnmodified(key) && (modifiers & PrimaryModifiers) == 0)
        {
            throw new ArgumentException($"The hotkey key '{CanonicalKeyNames[(int)key]}' requires Ctrl, Alt, or Win.", nameof(modifiers));
        }

        if (IsReserved(modifiers, key))
        {
            throw new ArgumentException($"The hotkey combination '{FormatUnchecked(modifiers, key)}' is reserved by the operating system.", nameof(key));
        }

        Modifiers = modifiers;
        Key = key;
    }

    private HotkeyGesture(HotkeyModifiers modifiers, HotkeyKey key, bool validated)
    {
        _ = validated;
        Modifiers = modifiers;
        Key = key;
    }

    public HotkeyModifiers Modifiers { get; }

    public HotkeyKey Key { get; }

    /// <summary><see langword="true"/> when this value represents an unbound shortcut (<see cref="Empty"/>).</summary>
    public bool IsEmpty => Key == HotkeyKey.None;

    /// <summary>Returns <see langword="true"/> if (<paramref name="modifiers"/>, <paramref name="key"/>) is an OS-reserved combination.</summary>
    public static bool IsReserved(HotkeyModifiers modifiers, HotkeyKey key)
    {
        // Reject Windows shell Win+[Shift]+letter/digit/punctuation combos unless Ctrl or Alt is also held.
        if ((modifiers & HotkeyModifiers.Win) != 0
            && (modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Alt)) == 0
            && IsWinShellKey(key))
        {
            return true;
        }

        ReservedCombo[] table = ReservedCombinations;
        for (int i = 0; i < table.Length; i++)
        {
            ref readonly ReservedCombo entry = ref table[i];
            if (entry.Key == key && (modifiers & ~entry.IgnoredModifiers) == entry.Modifiers)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Validates and creates a gesture without throwing on invalid or reserved combinations.</summary>
    public static bool TryCreate(
        HotkeyModifiers modifiers,
        HotkeyKey key,
        out HotkeyGesture gesture,
        out HotkeyParseError error)
    {
        if ((modifiers & ~AllModifiers) != 0 || !IsDefinedKey(key))
        {
            gesture = default;
            error = HotkeyParseError.UnknownToken;
            return false;
        }

        if (key == HotkeyKey.None)
        {
            gesture = default;
            error = modifiers == HotkeyModifiers.None ? HotkeyParseError.Empty : HotkeyParseError.ModifierOnly;
            return false;
        }

        if (!AllowsUnmodified(key) && (modifiers & PrimaryModifiers) == 0)
        {
            gesture = default;
            error = HotkeyParseError.RequiresModifier;
            return false;
        }

        if (IsReserved(modifiers, key))
        {
            gesture = default;
            error = HotkeyParseError.Reserved;
            return false;
        }

        gesture = new HotkeyGesture(modifiers, key, validated: true);
        error = HotkeyParseError.None;
        return true;
    }

    public static bool TryParse(string? input, out HotkeyGesture gesture) =>
        TryParse(input, out gesture, out _);

    public static bool TryParse(string? input, out HotkeyGesture gesture, out HotkeyParseError error)
    {
        if (input is null)
        {
            gesture = default;
            error = HotkeyParseError.Empty;
            return false;
        }

        return TryParse(input.AsSpan(), out gesture, out error);
    }

    public static bool TryParse(ReadOnlySpan<char> input, out HotkeyGesture gesture) =>
        TryParse(input, out gesture, out _);

    /// <summary>
    /// Parses a culture-invariant gesture string such as <c>Ctrl+Alt+C</c> without heap allocations.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> input, out HotkeyGesture gesture, out HotkeyParseError error)
    {
        ReadOnlySpan<char> trimmed = input.Trim();
        if (trimmed.IsEmpty)
        {
            gesture = default;
            error = HotkeyParseError.Empty;
            return false;
        }

        HotkeyModifiers modifiers = HotkeyModifiers.None;
        HotkeyKey key = HotkeyKey.None;

        ReadOnlySpan<char> remaining = trimmed;
        while (true)
        {
            int plusIndex = remaining.IndexOf('+');
            ReadOnlySpan<char> token;
            bool hasMore;
            if (plusIndex < 0)
            {
                token = remaining.Trim();
                hasMore = false;
            }
            else
            {
                token = remaining[..plusIndex].Trim();
                remaining = remaining[(plusIndex + 1)..];
                hasMore = true;
            }

            if (token.IsEmpty)
            {
                gesture = default;
                error = HotkeyParseError.EmptyToken;
                return false;
            }

            if (TryParseModifier(token, out HotkeyModifiers modifier))
            {
                if ((modifiers & modifier) != 0)
                {
                    gesture = default;
                    error = HotkeyParseError.DuplicateModifier;
                    return false;
                }

                modifiers |= modifier;
            }
            else if (KeySpanLookup.TryGetValue(token, out HotkeyKey parsedKey))
            {
                if (key != HotkeyKey.None)
                {
                    gesture = default;
                    error = HotkeyParseError.MultipleKeys;
                    return false;
                }

                key = parsedKey;
            }
            else
            {
                gesture = default;
                error = HotkeyParseError.UnknownToken;
                return false;
            }

            if (!hasMore)
            {
                break;
            }
        }

        if (key == HotkeyKey.None)
        {
            gesture = default;
            error = HotkeyParseError.ModifierOnly;
            return false;
        }

        if (!AllowsUnmodified(key) && (modifiers & PrimaryModifiers) == 0)
        {
            gesture = default;
            error = HotkeyParseError.RequiresModifier;
            return false;
        }

        if (IsReserved(modifiers, key))
        {
            gesture = default;
            error = HotkeyParseError.Reserved;
            return false;
        }

        gesture = new HotkeyGesture(modifiers, key, validated: true);
        error = HotkeyParseError.None;
        return true;
    }

    public static HotkeyGesture Parse(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return Parse(input.AsSpan());
    }

    public static HotkeyGesture Parse(ReadOnlySpan<char> input)
    {
        if (TryParse(input, out HotkeyGesture gesture, out HotkeyParseError error))
        {
            return gesture;
        }

        throw new FormatException(GetErrorMessage(error));
    }

    public int CompareTo(HotkeyGesture other)
    {
        int modifierCompare = ((byte)Modifiers).CompareTo((byte)other.Modifiers);
        return modifierCompare != 0 ? modifierCompare : ((ushort)Key).CompareTo((ushort)other.Key);
    }

    public bool TryFormat(
        Span<char> destination,
        out int charsWritten,
        ReadOnlySpan<char> format = default,
        IFormatProvider? provider = null)
    {
        if (IsEmpty)
        {
            charsWritten = 0;
            return true;
        }

        return TryFormatCore(Modifiers, Key, destination, out charsWritten);
    }

    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    public override string ToString()
    {
        if (IsEmpty)
        {
            return string.Empty;
        }

        return FormatUnchecked(Modifiers, Key);
    }

    private static string FormatUnchecked(HotkeyModifiers modifiers, HotkeyKey key)
    {
        Span<char> buffer = stackalloc char[MaxFormattedLength];
        if (!TryFormatCore(modifiers, key, buffer, out int written))
        {
            throw new InvalidOperationException("Formatted hotkey gesture exceeded internal buffer.");
        }

        return new string(buffer[..written]);
    }

    private static bool TryFormatCore(HotkeyModifiers modifiers, HotkeyKey key, Span<char> destination, out int charsWritten)
    {
        int pos = 0;
        if ((modifiers & HotkeyModifiers.Control) != 0 && !TryAppendToken(destination, ref pos, "Ctrl+"))
        {
            charsWritten = 0;
            return false;
        }

        if ((modifiers & HotkeyModifiers.Alt) != 0 && !TryAppendToken(destination, ref pos, "Alt+"))
        {
            charsWritten = 0;
            return false;
        }

        if ((modifiers & HotkeyModifiers.Shift) != 0 && !TryAppendToken(destination, ref pos, "Shift+"))
        {
            charsWritten = 0;
            return false;
        }

        if ((modifiers & HotkeyModifiers.Win) != 0 && !TryAppendToken(destination, ref pos, "Win+"))
        {
            charsWritten = 0;
            return false;
        }

        string keyName = CanonicalKeyNames[(int)key];
        if (!TryAppendToken(destination, ref pos, keyName))
        {
            charsWritten = 0;
            return false;
        }

        charsWritten = pos;
        return true;
    }

    private static bool TryAppendToken(Span<char> destination, ref int pos, string token)
    {
        if (pos + token.Length > destination.Length)
        {
            return false;
        }

        token.AsSpan().CopyTo(destination[pos..]);
        pos += token.Length;
        return true;
    }

    private static bool TryParseModifier(ReadOnlySpan<char> token, out HotkeyModifiers modifier)
    {
        if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Control", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Control;
            return true;
        }

        if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Alt;
            return true;
        }

        if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Shift;
            return true;
        }

        if (token.Equals("Win", StringComparison.OrdinalIgnoreCase)
            || token.Equals("Windows", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Win;
            return true;
        }

        modifier = HotkeyModifiers.None;
        return false;
    }

    private static bool AllowsUnmodified(HotkeyKey key) =>
        key is (>= HotkeyKey.F1 and <= HotkeyKey.F24)
            or (>= HotkeyKey.MediaPlayPause and <= HotkeyKey.VolumeUp);

    private static bool IsWinShellKey(HotkeyKey key) =>
        key is (>= HotkeyKey.A and <= HotkeyKey.Z)
            or (>= HotkeyKey.D0 and <= HotkeyKey.D9)
            or (>= HotkeyKey.Minus and <= HotkeyKey.Backtick);

    private static bool IsDefinedKey(HotkeyKey key)
    {
        int index = (int)key;
        return index >= 0 && index < CanonicalKeyNames.Length && (key == HotkeyKey.None || CanonicalKeyNames[index].Length > 0);
    }

    private static string GetErrorMessage(HotkeyParseError error) => error switch
    {
        HotkeyParseError.Empty => "Hotkey gesture cannot be empty.",
        HotkeyParseError.EmptyToken => "Hotkey gesture contains an empty token.",
        HotkeyParseError.UnknownToken => "Hotkey gesture contains an unrecognised key or modifier.",
        HotkeyParseError.DuplicateModifier => "Hotkey gesture contains a duplicate modifier.",
        HotkeyParseError.ModifierOnly => "Hotkey gesture must include a non-modifier primary key.",
        HotkeyParseError.MultipleKeys => "Hotkey gesture cannot specify more than one primary key.",
        HotkeyParseError.RequiresModifier => "Hotkey gesture requires Ctrl, Alt, or Win for this key.",
        HotkeyParseError.Reserved => "Hotkey gesture is reserved by the operating system.",
        _ => "Invalid hotkey gesture.",
    };

    private static string[] BuildCanonicalKeyNames()
    {
        HotkeyKey[] values = Enum.GetValues<HotkeyKey>();
        int max = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if ((int)values[i] > max)
            {
                max = (int)values[i];
            }
        }

        string[] names = new string[max + 1];
        Array.Fill(names, string.Empty);

        for (int i = 0; i < values.Length; i++)
        {
            HotkeyKey key = values[i];
            if (key == HotkeyKey.None)
            {
                continue;
            }

            names[(int)key] = key is >= HotkeyKey.D0 and <= HotkeyKey.D9
                ? ((char)('0' + (key - HotkeyKey.D0))).ToString()
                : key.ToString();
        }

        return names;
    }

    private static FrozenDictionary<string, HotkeyKey> BuildKeyLookup()
    {
        var map = new Dictionary<string, HotkeyKey>(StringComparer.OrdinalIgnoreCase);

        foreach (HotkeyKey key in Enum.GetValues<HotkeyKey>())
        {
            if (key == HotkeyKey.None)
            {
                continue;
            }

            // Canonical name and enum name (covers D0-D9 as well as 0-9).
            map[CanonicalKeyNames[(int)key]] = key;
            map[key.ToString()] = key;
        }

        // Numpad shorthand aliases.
        for (int i = 0; i <= 9; i++)
        {
            map[$"Num{i}"] = (HotkeyKey)((ushort)HotkeyKey.NumPad0 + i);
        }

        map["Add"] = HotkeyKey.NumPadAdd;
        map["NumAdd"] = HotkeyKey.NumPadAdd;
        map["Subtract"] = HotkeyKey.NumPadSubtract;
        map["NumSubtract"] = HotkeyKey.NumPadSubtract;
        map["Multiply"] = HotkeyKey.NumPadMultiply;
        map["NumMultiply"] = HotkeyKey.NumPadMultiply;
        map["Divide"] = HotkeyKey.NumPadDivide;
        map["NumDivide"] = HotkeyKey.NumPadDivide;
        map["Decimal"] = HotkeyKey.NumPadDecimal;
        map["NumDecimal"] = HotkeyKey.NumPadDecimal;

        // Common named-key aliases.
        map["Spacebar"] = HotkeyKey.Space;
        map["Return"] = HotkeyKey.Enter;
        map["Esc"] = HotkeyKey.Escape;
        map["Back"] = HotkeyKey.Backspace;
        map["Del"] = HotkeyKey.Delete;
        map["Ins"] = HotkeyKey.Insert;
        map["PgUp"] = HotkeyKey.PageUp;
        map["Prior"] = HotkeyKey.PageUp;
        map["PgDn"] = HotkeyKey.PageDown;
        map["Next"] = HotkeyKey.PageDown;
        map["UpArrow"] = HotkeyKey.Up;
        map["DownArrow"] = HotkeyKey.Down;
        map["LeftArrow"] = HotkeyKey.Left;
        map["RightArrow"] = HotkeyKey.Right;
        map["PrtSc"] = HotkeyKey.PrintScreen;
        map["Snapshot"] = HotkeyKey.PrintScreen;
        map["Break"] = HotkeyKey.Pause;

        // OEM / punctuation aliases (named and single-character literals; '+' remains the token separator).
        map["-"] = HotkeyKey.Minus;
        map["="] = HotkeyKey.Equals;
        map["["] = HotkeyKey.LeftBracket;
        map["]"] = HotkeyKey.RightBracket;
        map[";"] = HotkeyKey.Semicolon;
        map["'"] = HotkeyKey.Quote;
        map[","] = HotkeyKey.Comma;
        map["."] = HotkeyKey.Period;
        map["/"] = HotkeyKey.Slash;
        map["\\"] = HotkeyKey.Backslash;
        map["`"] = HotkeyKey.Backtick;
        map["OemMinus"] = HotkeyKey.Minus;
        map["Plus"] = HotkeyKey.Equals;
        map["OemPlus"] = HotkeyKey.Equals;
        map["OemOpenBrackets"] = HotkeyKey.LeftBracket;
        map["OemCloseBrackets"] = HotkeyKey.RightBracket;
        map["OemSemicolon"] = HotkeyKey.Semicolon;
        map["Oem1"] = HotkeyKey.Semicolon;
        map["Apostrophe"] = HotkeyKey.Quote;
        map["OemQuotes"] = HotkeyKey.Quote;
        map["Oem7"] = HotkeyKey.Quote;
        map["OemComma"] = HotkeyKey.Comma;
        map["Dot"] = HotkeyKey.Period;
        map["OemPeriod"] = HotkeyKey.Period;
        map["OemQuestion"] = HotkeyKey.Slash;
        map["Oem2"] = HotkeyKey.Slash;
        map["OemPipe"] = HotkeyKey.Backslash;
        map["Oem5"] = HotkeyKey.Backslash;
        map["Grave"] = HotkeyKey.Backtick;
        map["Tilde"] = HotkeyKey.Backtick;
        map["OemTilde"] = HotkeyKey.Backtick;
        map["Oem3"] = HotkeyKey.Backtick;

        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct ReservedCombo(
        HotkeyModifiers Modifiers,
        HotkeyKey Key,
        HotkeyModifiers IgnoredModifiers,
        string Reason);
}
