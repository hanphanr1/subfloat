using SubFloat.App.Features.Shell;

namespace SubFloat.App.Features.Setup;

/// <summary>
/// Manages the lazy Setup window lifecycle (SPEC §4.9 RAM-light):
/// never instantiates the WPF window or its view model until <see cref="Show"/> is called,
/// and clears its reference on close so memory returns to the idle baseline.
/// </summary>
public sealed class SetupCoordinator : ISetupWindowService, IDisposable
{
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<ISetupWindowHost> _createHost;

    private ISetupWindowHost? _host;
    private bool _isShuttingDown;
    private bool _disposed;

    public SetupCoordinator(IUiDispatcher dispatcher, Func<ISetupWindowHost> createHost)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _createHost = createHost ?? throw new ArgumentNullException(nameof(createHost));
    }

    public bool IsOpen => _host is { IsVisible: true };

    public bool IsShuttingDown => Volatile.Read(ref _isShuttingDown);

    public void Show()
    {
        if (_disposed || _isShuttingDown)
        {
            return;
        }

        RunOnUiThread(ShowOnUiThread);
    }

    public void Close()
    {
        if (_disposed)
        {
            return;
        }

        RunOnUiThread(CloseOnUiThread);
    }

    public void Shutdown()
    {
        if (Volatile.Read(ref _isShuttingDown))
        {
            return;
        }

        Volatile.Write(ref _isShuttingDown, true);
        if (_dispatcher.CheckAccess())
        {
            CloseOnUiThread();
            return;
        }

        _dispatcher.InvokeAsync(CloseOnUiThread);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            Shutdown();
        }
        else
        {
            _isShuttingDown = true;
        }

        _disposed = true;
    }

    private void ShowOnUiThread()
    {
        if (_disposed || _isShuttingDown)
        {
            return;
        }

        if (_host is null)
        {
            _host = _createHost();
            _host.Closed += OnHostClosed;
            _host.Show();
            return;
        }

        if (_host.IsVisible)
        {
            _host.Activate();
        }
        else
        {
            _host.Show();
        }
    }

    private void CloseOnUiThread()
    {
        if (_host is null)
        {
            return;
        }

        ISetupWindowHost current = _host;
        _host = null;
        current.Closed -= OnHostClosed;
        current.Close();
    }

    private void OnHostClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(_host, sender) && _host is not null)
        {
            _host.Closed -= OnHostClosed;
            _host = null;
        }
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
