using SubFloat.App.Features.Controller;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Shell;

/// <summary>
/// Adapts <see cref="AppController"/> to <see cref="IShellController"/> and stamps every published
/// <see cref="SettingsSnapshot"/> with a strictly increasing version under <c>_refreshGate</c> so
/// concurrent continuations cannot regress cached or bound settings.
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

    /// <summary>Returns a detached copy of controller settings without mutating the monotonic cache or version.</summary>
    public Task<AppSettings> GetSettingsAsync() => _controller.GetSettingsAsync();

    /// <summary>
    /// Serialized snapshot fetch under <c>_refreshGate</c> pairing the exact returned <see cref="AppSettings"/>
    /// with its stamped monotonic <see cref="SettingsSnapshot.Version"/>.
    /// </summary>
    public Task<SettingsSnapshot> GetSettingsSnapshotAsync() => RefreshSettingsCoreAsync(notify: false);

    public async Task InitializeAsync()
    {
        await _controller.InitializeAsync().ConfigureAwait(false);
        await RefreshSettingsCoreAsync(notify: true).ConfigureAwait(false);
    }

    public Task StartAsync() => _controller.StartAsync();

    public Task StopAsync() => _controller.StopAsync();

    public Task PauseAsync() => _controller.PauseAsync();

    public Task ResumeAsync() => _controller.ResumeAsync();

    public Task TogglePauseAsync() => _controller.TogglePauseAsync();

    public async Task SetModeAsync(CaptionMode mode)
    {
        await _controller.SetModeAsync(mode).ConfigureAwait(false);
        await RefreshSettingsCoreAsync(notify: true).ConfigureAwait(false);
    }

    public async Task SetLockedAsync(bool locked)
    {
        await _controller.SetLockedAsync(locked).ConfigureAwait(false);
        await RefreshSettingsCoreAsync(notify: true).ConfigureAwait(false);
    }

    public Task SetOverlayVisibleAsync(bool visible) => _controller.SetOverlayVisibleAsync(visible);

    public async Task UpdateSettingsAsync(Action<AppSettings> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        await _controller.UpdateSettingsAsync(edit).ConfigureAwait(false);
        await RefreshSettingsCoreAsync(notify: true).ConfigureAwait(false);
    }

    public Task OnlineKeyChangedAsync() => _controller.RefreshOnlineKeyAsync();

    public async Task<bool> ExecuteFixAsync(AppFixAction fix)
    {
        bool handled = await _controller.ExecuteFixAsync(fix).ConfigureAwait(false);
        if (handled)
        {
            await RefreshSettingsCoreAsync(notify: true).ConfigureAwait(false);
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

    private async Task<SettingsSnapshot> RefreshSettingsCoreAsync(bool notify)
    {
        if (_disposed)
        {
            lock (_settingsGate)
            {
                return new SettingsSnapshot(_settingsVersion, Clone(_cachedSettings));
            }
        }

        // Serialize refresh+stamp so concurrent continuations always fetch and publish in monotonic order.
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                lock (_settingsGate)
                {
                    return new SettingsSnapshot(_settingsVersion, Clone(_cachedSettings));
                }
            }

            AppSettings latest = await _controller.GetSettingsAsync().ConfigureAwait(false);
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

            return new SettingsSnapshot(version, Clone(latest));
        }
        finally
        {
            _refreshGate.Release();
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
