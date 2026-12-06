using System.Windows;
using System.Windows.Controls;

namespace SubFloat.App.Features.About;

/// <summary>
/// About &amp; Licences page view. Lazy-loads <c>THIRD_PARTY_NOTICES.md</c> on first load
/// and forwards disposal to <see cref="AboutViewModel"/> to unsubscribe cleanly from localisation events.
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
        _viewModel.Dispose();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed)
        {
            _viewModel.EnsureNoticesLoaded();
        }
    }
}
