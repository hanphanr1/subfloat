using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Shell;
using SubFloat.App.Design;

namespace SubFloat.App.Features.Shell;

/// <summary>Main settings and overview window with a custom Fluent title bar and left navigation rail.</summary>
public partial class MainWindow : Window
{
    private readonly ShellViewModel _viewModel;

    public MainWindow(ShellViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        ThemeManager.EnsureWpfUiResourcesLoaded(Application.Current?.Resources);
        DataContext = viewModel;
        InitializeComponent();

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 40,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        StateChanged += OnWindowStateChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += OnWindowClosed;
        UpdateMaximizeTooltip();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateMaximizeTooltip();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.MaximizeTooltip) or nameof(ShellViewModel.RestoreTooltip))
        {
            UpdateMaximizeTooltip();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        StateChanged -= OnWindowStateChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Closed -= OnWindowClosed;
    }

    private void UpdateMaximizeTooltip()
    {
        string label = WindowState == WindowState.Maximized ? _viewModel.RestoreTooltip : _viewModel.MaximizeTooltip;
        MaximizeRestoreButton.ToolTip = label;
        AutomationProperties.SetName(MaximizeRestoreButton, label);
    }
}
