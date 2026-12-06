using System.Windows;

namespace SubFloat.App.Features.Setup;

public partial class SetupWindow : Window
{
    public SetupWindow(SetupViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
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
