using System.Windows;
using System.Windows.Controls;

namespace SubFloat.App.Features.CaptionSettings;

/// <summary>Captions settings page hosting appearance controls, position presets, and the live preview renderer.</summary>
public partial class CaptionSettingsView : UserControl
{
    public CaptionSettingsView(CaptionSettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (DataContext is CaptionSettingsViewModel vm)
        {
            _ = vm.LoadAsync();
        }
    }
}
