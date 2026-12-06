using System.Windows;
using System.Windows.Shell;

namespace SubFloat.App.Features.Shell;

/// <summary>Main settings and overview window with a custom Fluent title bar and left navigation rail.</summary>
public partial class MainWindow : Window
{
    public MainWindow(ShellViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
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
        UpdateMaximizeTooltip();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateMaximizeTooltip();

    private void UpdateMaximizeTooltip()
    {
        if (DataContext is not ShellViewModel vm)
        {
            return;
        }

        string label = WindowState == WindowState.Maximized ? vm.RestoreTooltip : vm.MaximizeTooltip;
        MaximizeRestoreButton.ToolTip = label;
    }
}
