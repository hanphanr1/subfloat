using System.Windows;
using System.Windows.Controls;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>Audio settings page hosting source selection, device/application pickers, recovery banners, and level meter.</summary>
public partial class AudioSettingsView : UserControl
{
    public AudioSettingsView(AudioSettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (DataContext is AudioSettingsViewModel vm)
        {
            _ = vm.LoadAsync();
        }
    }
}
