using SubFloat.App.Features.Controller;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Shell;

/// <summary>
/// Adapts <see cref="AppController"/> to <see cref="IShellController"/> and stamps every published
/// <see cref="SettingsSnapshot"/> with a strictly increasing version so concurrent continuations
/// cannot regress cached or bound settings.
/// </summary>
public sealed class AppControllerAdapter : IShellController, IDisposable
{
    private readonly AppController _controller;
    private readonly Lock _settingsGate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private AppSettings _cachedSettings = new();
    private long _settingsVersion;
    private bool _disposed;

    public AppControllerAdapter(AppController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _controller.StateChanged += OnControllerStateChanged;
        _controller.PresenterChanged += OnControllerPresenterChanged;
    }

    public event Action<AppState>? StateChanged;

    public event Action<SettingsSnapshot>? SettingsChanged;

    public event Action<CaptionPresenter?>? PresenterChanged;

    public AppState State => _controller.State;

    public CaptionPresenter? Presenter => _controller.Presenter;

    public long SettingsVersion
    {
        get
        {
            lock (_settingsGate)
            {
                return _settingsVersion;
            }
        }
    }

    public AppSettings CurrentSettings
    {
        get
        {
            lock (_settingsGate)
            {
                return Clone(_cachedSettings);
            }
        }
    }

    public async Task<AppSettings> GetSettingsAsync()
    {
        AppSettings latest = await _controller.GetSettingsAsync().ConfigureAwait(false);
        UpdateCachedSettings(latest, notify: false);
        return Clone(latest);
    }

    public async Task InitializeAsync()
    {
        await _controller.InitializeAsync().ConfigureAwait(false);
        await RefreshSettingsAndNotifyAsync().ConfigureAwait(false);
    }

    public Task StartAsync() => _controller.StartAsync();

    public Task StopAsync() => _controller.StopAsync();

    public Task PauseAsync() => _controller.PauseAsync();

    public Task ResumeAsync() => _controller.ResumeAsync();

    public Task TogglePauseAsync() => _controller.TogglePauseAsync();

    public async Task SetModeAsync(CaptionMode mode)
    {
        await _controller.SetModeAsync(mode).ConfigureAwait(false);
        await RefreshSettingsAndNotifyAsync().ConfigureAwait(false);
    }

    public async Task SetLockedAsync(bool locked)
    {
        await _controller.SetLockedAsync(locked).ConfigureAwait(false);
        await RefreshSettingsAndNotifyAsync().ConfigureAwait(false);
    }

    public Task SetOverlayVisibleAsync(bool visible) => _controller.SetOverlayVisibleAsync(visible);

    public async Task UpdateSettingsAsync(Action<AppSettings> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        await _controller.UpdateSettingsAsync(edit).ConfigureAwait(false);
        await RefreshSettingsAndNotifyAsync().ConfigureAwait(false);
    }

    public async Task<bool> ExecuteFixAsync(AppFixAction fix)
    {
        bool handled = await _controller.ExecuteFixAsync(fix).ConfigureAwait(false);
        if (handled)
        {
            await RefreshSettingsAndNotifyAsync().ConfigureAwait(false);
        }

        return handled;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _controller.StateChanged -= OnControllerStateChanged;
        _controller.PresenterChanged -= OnControllerPresenterChanged;
    }

    private async Task RefreshSettingsAndNotifyAsync()
    {
        if (_disposed)
        {
            return;
        }

        // Serialize refresh+stamp so concurrent continuations always fetch and publish in monotonic order.
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            AppSettings latest = await _controller.GetSettingsAsync().ConfigureAwait(false);
            UpdateCachedSettings(latest, notify: true);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private void UpdateCachedSettings(AppSettings latest, bool notify)
    {
        // AppController.GetSettingsAsync already returns a fresh detached copy.
        long version;
        lock (_settingsGate)
        {
            _cachedSettings = latest;
            version = ++_settingsVersion;
        }

        if (notify && !_disposed && SettingsChanged is { } handlers)
        {
            handlers.Invoke(new SettingsSnapshot(version, Clone(latest)));
        }
    }

    private void OnControllerStateChanged(AppState state)
    {
        if (!_disposed)
        {
            StateChanged?.Invoke(state);
        }
    }

    private void OnControllerPresenterChanged(CaptionPresenter? presenter)
    {
        if (!_disposed)
        {
            PresenterChanged?.Invoke(presenter);
        }
    }

    private static AppSettings Clone(AppSettings source) =>
        SettingsJson.Deserialize(SettingsJson.Serialize(source));
}
