using SubFloat.App.Features.Controller;

namespace SubFloat.App.Features.Shell;

/// <summary>
/// Manages the lazy main window lifecycle: creates the window host on first <see cref="Show"/>,
/// intercepts user close to hide to tray and release active page view models (RAM-light),
/// and performs a real close on application shutdown.
/// </summary>
public sealed class MainWindowCoordinator : IMainWindowService, IDisposable
{
    private readonly ShellViewModel _viewModel;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<IMainWindowHost> _createHost;

    private IMainWindowHost? _host;
    private bool _isShuttingDown;
    private bool _disposed;

    public MainWindowCoordinator(
        ShellViewModel viewModel,
        IUiDispatcher dispatcher,
        Func<IMainWindowHost> createHost)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _createHost = createHost ?? throw new ArgumentNullException(nameof(createHost));
    }

    public bool IsOpen => _host is { IsVisible: true };

    public string? ActivePageId => _viewModel.SelectedItem?.Id;

    public void Show(string? pageId = null)
    {
        if (_disposed || _isShuttingDown)
        {
            return;
        }

        RunOnUiThread(() => ShowOnUiThread(pageId));
    }

    public void Hide()
    {
        if (_disposed)
        {
            return;
        }

        RunOnUiThread(HideOnUiThread);
    }

    public bool Navigate(string pageId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(pageId))
        {
            return false;
        }

        if (_dispatcher.CheckAccess())
        {
            return _viewModel.Navigate(pageId);
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                _viewModel.Navigate(pageId);
            }
        });
        return true;
    }

    public bool TryNavigateForFix(AppFixAction fix)
    {
        if (_disposed)
        {
            return false;
        }

        if (_dispatcher.CheckAccess())
        {
            return _viewModel.TryNavigateForFix(fix);
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                _viewModel.TryNavigateForFix(fix);
            }
        });
        return true;
    }

    /// <summary>Closes the main window cleanly during app exit and disposes active page content.</summary>
    public void Shutdown()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        RunOnUiThread(() =>
        {
            _viewModel.ClearActiveContent();
            if (_host is not null)
            {
                _host.ClosingRequested -= OnHostClosingRequested;
                _host.CloseForShutdown();
                _host = null;
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Shutdown();
        _disposed = true;
        _viewModel.Dispose();
    }

    private void ShowOnUiThread(string? pageId)
    {
        if (_disposed || _isShuttingDown)
        {
            return;
        }

        bool created = false;
        if (_host is null)
        {
            _host = _createHost();
            _host.ClosingRequested += OnHostClosingRequested;
            created = true;
        }

        if (!string.IsNullOrWhiteSpace(pageId))
        {
            _viewModel.Navigate(pageId);
        }
        else
        {
            _viewModel.EnsureActivePageLoaded();
        }

        if (created || !_host.IsVisible)
        {
            _host.Show();
        }
        else
        {
            _host.Activate();
        }
    }

    private void HideOnUiThread()
    {
        if (_host is null)
        {
            return;
        }

        _host.Hide();
        _viewModel.ClearActiveContent();
    }

    private void OnHostClosingRequested(object? sender, WindowClosingRequest e)
    {
        if (_isShuttingDown)
        {
            _viewModel.ClearActiveContent();
            return;
        }

        // Hide to tray instead of terminating the tray app; release active page VMs to stay RAM-light.
        e.Cancel = true;
        HideOnUiThread();
    }

    private void RunOnUiThread(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.InvokeAsync(action);
        }
    }
}
