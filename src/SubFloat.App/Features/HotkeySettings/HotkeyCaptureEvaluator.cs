using System.Text;
using SubFloat.App.Features.Hotkeys;
using SubFloat.Core.Hotkeys;

namespace SubFloat.App.Features.HotkeyPreferences;

/// <summary>Outcome of evaluating a single key-down press during hotkey capture.</summary>
public enum HotkeyCaptureOutcome
{
    None = 0,
    PendingModifiersOnly,
    Captured,
    Cancelled,
    Cleared,
    ExitFocus,
    RejectedRequiresModifier,
    RejectedReserved,
    RejectedUnsupportedKey,
}

/// <summary>Structured result from <see cref="HotkeyCaptureEvaluator.Evaluate"/>.</summary>
public readonly record struct HotkeyCaptureResult(
    HotkeyCaptureOutcome Outcome,
    HotkeyGesture Gesture,
    HotkeyModifiers Modifiers,
    string? RawAttemptedText = null);

/// <summary>
/// Platform-independent key capture evaluator for the hotkey recorder control.
/// Validates modifiers, rejects reserved Windows combinations and unmodified standard keys,
/// handles Esc (cancel), Backspace/Delete (clear), and unmodified Tab (keyboard focus exit).
/// </summary>
public static class HotkeyCaptureEvaluator
{
    public static HotkeyCaptureResult Evaluate(HotkeyModifiers modifiers, HotkeyKey key, bool isModifierKey)
    {
        if (isModifierKey)
        {
            return new HotkeyCaptureResult(
                modifiers != HotkeyModifiers.None ? HotkeyCaptureOutcome.PendingModifiersOnly : HotkeyCaptureOutcome.None,
                HotkeyGesture.Empty,
                modifiers);
        }

        if (key == HotkeyKey.Tab && (modifiers == HotkeyModifiers.None || modifiers == HotkeyModifiers.Shift))
        {
            return new HotkeyCaptureResult(HotkeyCaptureOutcome.ExitFocus, HotkeyGesture.Empty, HotkeyModifiers.None);
        }

        if (modifiers == HotkeyModifiers.None)
        {
            if (key == HotkeyKey.Escape)
            {
                return new HotkeyCaptureResult(HotkeyCaptureOutcome.Cancelled, HotkeyGesture.Empty, HotkeyModifiers.None);
            }

            if (key is HotkeyKey.Backspace or HotkeyKey.Delete)
            {
                return new HotkeyCaptureResult(HotkeyCaptureOutcome.Cleared, HotkeyGesture.Empty, HotkeyModifiers.None);
            }
        }

        if (key == HotkeyKey.None)
        {
            return new HotkeyCaptureResult(HotkeyCaptureOutcome.RejectedUnsupportedKey, HotkeyGesture.Empty, modifiers);
        }

        if (!HotkeyGesture.TryCreate(modifiers, key, out HotkeyGesture gesture, out HotkeyParseError error))
        {
            return error switch
            {
                HotkeyParseError.RequiresModifier => new HotkeyCaptureResult(
                    HotkeyCaptureOutcome.RejectedRequiresModifier,
                    HotkeyGesture.Empty,
                    modifiers,
                    FormatAttemptedCombo(modifiers, key)),
                HotkeyParseError.Reserved => new HotkeyCaptureResult(
                    HotkeyCaptureOutcome.RejectedReserved,
                    HotkeyGesture.Empty,
                    modifiers,
                    FormatAttemptedCombo(modifiers, key)),
                _ => new HotkeyCaptureResult(
                    HotkeyCaptureOutcome.RejectedUnsupportedKey,
                    HotkeyGesture.Empty,
                    modifiers,
                    FormatAttemptedCombo(modifiers, key)),
            };
        }

        if (!VirtualKeyMapper.TryToVirtualKey(gesture.Key, out _))
        {
            return new HotkeyCaptureResult(
                HotkeyCaptureOutcome.RejectedUnsupportedKey,
                HotkeyGesture.Empty,
                modifiers,
                gesture.ToString());
        }

        return new HotkeyCaptureResult(HotkeyCaptureOutcome.Captured, gesture, modifiers);
    }

    /// <summary>Formats held modifiers in canonical order (<c>Ctrl+Alt+Shift+Win</c>).</summary>
    public static string FormatModifiersPreview(HotkeyModifiers modifiers)
    {
        if (modifiers == HotkeyModifiers.None)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(24);
        AppendModifier(sb, modifiers, HotkeyModifiers.Control, "Ctrl");
        AppendModifier(sb, modifiers, HotkeyModifiers.Alt, "Alt");
        AppendModifier(sb, modifiers, HotkeyModifiers.Shift, "Shift");
        AppendModifier(sb, modifiers, HotkeyModifiers.Win, "Win");
        return sb.ToString();
    }

    /// <summary>Formats an attempted combination (including reserved combos that cannot construct <see cref="HotkeyGesture"/>).</summary>
    public static string FormatAttemptedCombo(HotkeyModifiers modifiers, HotkeyKey key)
    {
        string prefix = FormatModifiersPreview(modifiers);
        string keyName = key is >= HotkeyKey.D0 and <= HotkeyKey.D9
            ? ((char)('0' + (key - HotkeyKey.D0))).ToString()
            : key == HotkeyKey.None
                ? string.Empty
                : key.ToString();

        if (prefix.Length == 0)
        {
            return keyName;
        }

        return keyName.Length == 0 ? prefix : $"{prefix}+{keyName}";
    }

    private static void AppendModifier(StringBuilder sb, HotkeyModifiers active, HotkeyModifiers flag, string label)
    {
        if ((active & flag) == 0)
        {
            return;
        }

        if (sb.Length > 0)
        {
            sb.Append('+');
        }

        sb.Append(label);
    }
}
