using SubFloat.App.Features.HotkeyPreferences;
using SubFloat.Core.Hotkeys;
using Xunit;

namespace SubFloat.App.Tests.HotkeyPreferences;

public sealed class HotkeyCaptureEvaluatorTests
{
    [Fact]
    public void ModifierOnly_returns_PendingModifiersOnly_with_canonical_preview()
    {
        HotkeyCaptureResult result = HotkeyCaptureEvaluator.Evaluate(
            HotkeyModifiers.Alt | HotkeyModifiers.Control,
            HotkeyKey.None,
            isModifierKey: true);

        Assert.Equal(HotkeyCaptureOutcome.PendingModifiersOnly, result.Outcome);
        Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Alt, result.Modifiers);
        Assert.Equal("Ctrl+Alt", HotkeyCaptureEvaluator.FormatModifiersPreview(result.Modifiers));
    }

    [Fact]
    public void Escape_without_modifiers_cancels_and_Backspace_or_Delete_clears()
    {
        HotkeyCaptureResult esc = HotkeyCaptureEvaluator.Evaluate(HotkeyModifiers.None, HotkeyKey.Escape, isModifierKey: false);
        Assert.Equal(HotkeyCaptureOutcome.Cancelled, esc.Outcome);

        HotkeyCaptureResult back = HotkeyCaptureEvaluator.Evaluate(HotkeyModifiers.None, HotkeyKey.Backspace, isModifierKey: false);
        Assert.Equal(HotkeyCaptureOutcome.Cleared, back.Outcome);

        HotkeyCaptureResult del = HotkeyCaptureEvaluator.Evaluate(HotkeyModifiers.None, HotkeyKey.Delete, isModifierKey: false);
        Assert.Equal(HotkeyCaptureOutcome.Cleared, del.Outcome);
    }

    [Fact]
    public void Tab_and_ShiftTab_exit_focus_for_keyboard_accessibility()
    {
        HotkeyCaptureResult tab = HotkeyCaptureEvaluator.Evaluate(HotkeyModifiers.None, HotkeyKey.Tab, isModifierKey: false);
        Assert.Equal(HotkeyCaptureOutcome.ExitFocus, tab.Outcome);

        HotkeyCaptureResult shiftTab = HotkeyCaptureEvaluator.Evaluate(HotkeyModifiers.Shift, HotkeyKey.Tab, isModifierKey: false);
        Assert.Equal(HotkeyCaptureOutcome.ExitFocus, shiftTab.Outcome);
    }

    [Theory]
    [InlineData(HotkeyModifiers.Control | HotkeyModifiers.Shift, HotkeyKey.K, "Ctrl+Shift+K")]
    [InlineData(HotkeyModifiers.None, HotkeyKey.F9, "F9")]
    [InlineData(HotkeyModifiers.None, HotkeyKey.MediaPlayPause, "MediaPlayPause")]
    public void Valid_combos_and_unmodified_function_or_media_keys_capture(
        HotkeyModifiers modifiers,
        HotkeyKey key,
        string expectedFormatted)
    {
        HotkeyCaptureResult result = HotkeyCaptureEvaluator.Evaluate(modifiers, key, isModifierKey: false);

        Assert.Equal(HotkeyCaptureOutcome.Captured, result.Outcome);
        Assert.Equal(expectedFormatted, result.Gesture.ToString());
    }

    [Fact]
    public void Unmodified_letter_is_rejected_with_RequiresModifier()
    {
        HotkeyCaptureResult result = HotkeyCaptureEvaluator.Evaluate(HotkeyModifiers.None, HotkeyKey.C, isModifierKey: false);

        Assert.Equal(HotkeyCaptureOutcome.RejectedRequiresModifier, result.Outcome);
        Assert.True(result.Gesture.IsEmpty);
    }

    [Fact]
    public void Reserved_windows_shortcut_is_rejected_with_formatted_attempt()
    {
        HotkeyCaptureResult result = HotkeyCaptureEvaluator.Evaluate(HotkeyModifiers.Alt, HotkeyKey.F4, isModifierKey: false);

        Assert.Equal(HotkeyCaptureOutcome.RejectedReserved, result.Outcome);
        Assert.Equal("Alt+F4", result.RawAttemptedText);
    }
}
