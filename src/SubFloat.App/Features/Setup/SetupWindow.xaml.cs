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
        viewModel.TakeMiniMaxKey = TakeMiniMaxKey;
        Closed += OnWindowClosed;
    }

    private string TakeMiniMaxKey()
    {
        string key = MiniMaxKeyBox.Password;
        MiniMaxKeyBox.Clear();
        return key;
    }

    private async void OnTestMiniMaxKey(object sender, RoutedEventArgs e)
    {
        if (DataContext is SetupViewModel viewModel)
        {
            await viewModel.TestMiniMaxKeyAsync(TakeMiniMaxKey());
        }
    }

    private void OnSkipMiniMax(object sender, RoutedEventArgs e)
    {
        MiniMaxKeyBox.Clear();
        if (DataContext is SetupViewModel viewModel)
        {
            viewModel.SelectOfflineTranslation();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Closed -= OnWindowClosed;
        MiniMaxKeyBox.Clear();
        object? context = DataContext;
        DataContext = null;
        if (context is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
