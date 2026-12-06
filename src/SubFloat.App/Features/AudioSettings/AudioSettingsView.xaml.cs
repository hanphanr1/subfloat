using System.Windows;
using System.Windows.Controls;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>
/// Audio settings page hosting source selection, device/application pickers, recovery banners, and level meter.
/// Stops the live level test automatically when the host window is minimised or deactivated to keep idle CPU at 0 %.
/// </summary>
public partial class AudioSettingsView : UserControl
{
    private Window? _hostWindow;
    private bool _hasLoadedOnce;

    public AudioSettingsView(AudioSettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindow(Window.GetWindow(this));
        if (!_hasLoadedOnce)
        {
            _hasLoadedOnce = true;
            if (DataContext is AudioSettingsViewModel vm)
            {
                _ = vm.LoadAsync();
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindow(null);
        if (DataContext is AudioSettingsViewModel vm)
        {
            _ = vm.StopLevelTestAsync();
        }
    }

    private void AttachHostWindow(Window? window)
    {
        if (ReferenceEquals(_hostWindow, window))
        {
            return;
        }

        if (_hostWindow is not null)
        {
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow.StateChanged -= OnHostWindowStateChanged;
        }

        _hostWindow = window;
        if (_hostWindow is not null)
        {
            _hostWindow.Deactivated += OnHostWindowDeactivated;
            _hostWindow.StateChanged += OnHostWindowStateChanged;
        }
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        if (DataContext is AudioSettingsViewModel vm)
        {
            _ = vm.StopLevelTestAsync();
        }
    }

    private void OnHostWindowStateChanged(object? sender, EventArgs e)
    {
        if (_hostWindow is { WindowState: WindowState.Minimized } && DataContext is AudioSettingsViewModel vm)
        {
            _ = vm.StopLevelTestAsync();
        }
    }
}
