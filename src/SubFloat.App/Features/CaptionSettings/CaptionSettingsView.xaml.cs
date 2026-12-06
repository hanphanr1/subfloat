using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SubFloat.App.Features.CaptionPreferences;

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

    private void OnSliderDragStarted(object sender, DragStartedEventArgs e)
    {
        if (DataContext is CaptionSettingsViewModel vm)
        {
            vm.BeginSliderDrag();
        }
    }

    private void OnSliderDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (DataContext is CaptionSettingsViewModel vm)
        {
            vm.EndSliderDrag();
        }
    }

    private void OnSliderCommitRequested(object sender, RoutedEventArgs e)
    {
        if (DataContext is CaptionSettingsViewModel vm)
        {
            vm.CommitPendingSliderEdit();
        }
    }
}
