using System.Windows;
using SubFloat.App.Design;

namespace SubFloat.App.Features.Setup;

public partial class SetupWindow : Window
{
    public SetupWindow(SetupViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ThemeManager.EnsureWpfUiResourcesLoaded(Application.Current?.Resources);
        InitializeComponent();
        DataContext = viewModel;
        Closed += OnWindowClosed;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Closed -= OnWindowClosed;
        object? context = DataContext;
        DataContext = null;
        if (context is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
