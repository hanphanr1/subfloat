using System.Windows;
using System.Windows.Controls;

namespace SubFloat.App.Features.About;

/// <summary>
/// About &amp; Licences page view. Self-manages its localisation subscription across
/// <see cref="FrameworkElement.Loaded"/> and <see cref="FrameworkElement.Unloaded"/> so navigating away
/// never leaks a subscription even if the hosting shell does not call <see cref="Dispose"/>.
/// </summary>
public sealed partial class AboutPage : UserControl, IDisposable
{
    private readonly AboutViewModel _viewModel;
    private bool _disposed;

    public AboutPage(AboutViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _viewModel;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public AboutViewModel ViewModel => _viewModel;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        _viewModel.Dispose();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed)
        {
            _viewModel.OnPageLoaded();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed)
        {
            _viewModel.Detach();
        }
    }
}
