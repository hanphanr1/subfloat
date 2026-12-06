using System.Windows;
using System.Windows.Controls;

namespace SubFloat.App.Features.HotkeyPreferences;

/// <summary>Hotkeys settings page hosting global shortcut capture controls, conflict status, and defaults reset.</summary>
public partial class HotkeySettingsView : UserControl
{
    public HotkeySettingsView(HotkeySettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (DataContext is HotkeySettingsViewModel vm)
        {
            _ = vm.LoadAsync();
        }
    }
}
