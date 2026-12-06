using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SubFloat.App.Features.History;

/// <summary>
/// History page view. Loads sessions asynchronously once attached to the visual tree and manages safe keyboard
/// focus inside modal dialogs (Cancel focused by default on delete confirmations; focus restored on dialog close).
/// </summary>
public partial class HistoryView : UserControl
{
    private IInputElement? _focusBeforeModal;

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
            CaptureFocusBeforeModal();
            Dispatcher.BeginInvoke(() => ConfirmCancelButton.Focus());
        }
        else if (e.NewValue is false)
        {
            RestoreFocusAfterModalClosed();
        }
    }

    private void OnExportLayerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            CaptureFocusBeforeModal();
            Dispatcher.BeginInvoke(() => ExportConfirmButton.Focus());
        }
        else if (e.NewValue is false)
        {
            RestoreFocusAfterModalClosed();
        }
    }

    private void CaptureFocusBeforeModal()
    {
        if (_focusBeforeModal is not null)
        {
            return;
        }

        IInputElement? focused = Keyboard.FocusedElement;
        if (focused is DependencyObject dep
            && !IsDescendantOf(dep, ExportLayer)
            && !IsDescendantOf(dep, ConfirmationLayer))
        {
            _focusBeforeModal = focused;
        }
    }

    private void RestoreFocusAfterModalClosed()
    {
        if (ExportLayer.IsVisible || ConfirmationLayer.IsVisible)
        {
            return;
        }

        IInputElement? target = _focusBeforeModal;
        _focusBeforeModal = null;
        if (target is null)
        {
            return;
        }

        // Run after bindings re-enable PageRoot so Keyboard.Focus succeeds cleanly.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ExportLayer.IsVisible && !ConfirmationLayer.IsVisible && target is UIElement element && element.IsVisible && element.IsEnabled)
            {
                Keyboard.Focus(element);
            }
        });
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? current = node;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}
