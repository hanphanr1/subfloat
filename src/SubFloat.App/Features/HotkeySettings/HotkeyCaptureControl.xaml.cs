using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SubFloat.Core.Hotkeys;

namespace SubFloat.App.Features.HotkeyPreferences;

/// <summary>
/// Interactive shortcut capture field. Click or press Enter/Space (or click the row's Change button)
/// to record a key combination; Escape cancels, Backspace/Delete clears, unmodified Tab moves focus cleanly.
/// </summary>
public partial class HotkeyCaptureControl : UserControl
{
    private HotkeyRowViewModel? _observedRow;

    public HotkeyCaptureControl()
    {
        InitializeComponent();
        DataContextChanged += OnCaptureDataContextChanged;
        Loaded += OnCaptureLoaded;
        Unloaded += OnCaptureUnloaded;
    }

    private void OnCaptureLoaded(object sender, RoutedEventArgs e) =>
        AttachRow(DataContext as HotkeyRowViewModel);

    private void OnCaptureUnloaded(object sender, RoutedEventArgs e) =>
        AttachRow(null);

    private void OnCaptureDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        AttachRow(e.NewValue as HotkeyRowViewModel);

    private void AttachRow(HotkeyRowViewModel? next)
    {
        if (ReferenceEquals(_observedRow, next))
        {
            return;
        }

        if (_observedRow is not null)
        {
            _observedRow.PropertyChanged -= OnRowPropertyChanged;
        }

        _observedRow = next;
        if (_observedRow is not null)
        {
            _observedRow.PropertyChanged += OnRowPropertyChanged;
        }
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HotkeyRowViewModel.IsRecording)
            && _observedRow is { IsRecording: true }
            && !IsKeyboardFocusWithin)
        {
            Focus();
            Keyboard.Focus(this);
        }
    }

    private void OnCaptureMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not HotkeyRowViewModel row || FindOwnerViewModel() is not { } owner)
        {
            return;
        }

        e.Handled = true;
        Focus();
        Keyboard.Focus(this);
        if (!row.IsRecording)
        {
            owner.BeginCapture(row.Action);
        }
    }

    private void OnCapturePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not HotkeyRowViewModel row || FindOwnerViewModel() is not { } owner)
        {
            return;
        }

        if (!row.IsRecording)
        {
            if (e.Key is Key.Enter or Key.Space && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                owner.BeginCapture(row.Action);
            }

            return;
        }

        if (e.IsRepeat)
        {
            e.Handled = true;
            return;
        }

        (HotkeyModifiers modifiers, HotkeyKey key, bool isModifierKey) = WpfHotkeyKeyMapper.Map(e);

        // Allow unmodified Tab and Shift+Tab to move focus out of the capture field (SPEC §5.4 gate 9).
        if (!isModifierKey && key == HotkeyKey.Tab && (modifiers == HotkeyModifiers.None || modifiers == HotkeyModifiers.Shift))
        {
            owner.CancelCapture();
            return;
        }

        e.Handled = true;
        _ = owner.HandleCapturedKeyAsync(row.Action, modifiers, key, isModifierKey);
    }

    private void OnCapturePreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (DataContext is not HotkeyRowViewModel row || !row.IsRecording || FindOwnerViewModel() is not { } owner)
        {
            return;
        }

        e.Handled = true;
        owner.UpdateHeldModifiers(row.Action, WpfHotkeyKeyMapper.ReadCurrentModifiers());
    }

    private void OnCaptureLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DataContext is not HotkeyRowViewModel row || !row.IsRecording || FindOwnerViewModel() is not { } owner)
        {
            return;
        }

        // If focus moved to the same row's Cancel/Clear button, let that button's click command handle cancellation
        // instead of toggling capture back on.
        if (e.NewFocus is Button button && ReferenceEquals(button.DataContext, row))
        {
            return;
        }

        owner.CancelCapture();
    }

    private HotkeySettingsViewModel? FindOwnerViewModel()
    {
        DependencyObject? current = VisualTreeHelper.GetParent(this);
        while (current is not null)
        {
            if (current is FrameworkElement fe && fe.DataContext is HotkeySettingsViewModel vm)
            {
                return vm;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
