using System.Windows;
using System.Windows.Controls;

namespace SubFloat.App.Features.History;

/// <summary>
/// History page view. Loads sessions asynchronously once attached to the visual tree and manages safe keyboard
/// focus inside modal dialogs (Cancel focused by default on delete confirmations).
/// </summary>
public partial class HistoryView : UserControl
{
    public HistoryView(HistoryViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private HistoryViewModel? ViewModel => DataContext as HistoryViewModel;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (ViewModel is { } vm)
        {
            _ = vm.LoadAsync();
        }
    }

    private void OnConfirmationLayerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Focus Cancel by default so pressing Enter or Space never deletes history accidentally; Esc also cancels.
        if (e.NewValue is true)
        {
            Dispatcher.BeginInvoke(() => ConfirmCancelButton.Focus());
        }
    }

    private void OnExportLayerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            Dispatcher.BeginInvoke(() => ExportConfirmButton.Focus());
        }
    }
}
