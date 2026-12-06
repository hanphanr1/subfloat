using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Hosting;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// Owns the one overlay window and creates it lazily on the first <see cref="Show"/> (on the UI thread), so
/// registering the feature or starting the app creates no window (SPEC §4.9 RAM-light, AC20).
/// </summary>
public sealed class OverlayWindowService : IDisposable
{
    private OverlayWindow? _window;

    public bool IsCreated => _window is not null;

    /// <summary>The window once created, else <c>null</c>.</summary>
    public OverlayWindow? Window => _window;

    /// <summary>Shows the overlay for <paramref name="settings"/>, creating the window on first use.</summary>
    /// <exception cref="InvalidOperationException">The window already exists for a different settings object.</exception>
    public OverlayWindow Show(OverlaySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_window is not null && !ReferenceEquals(_window.Settings, settings))
        {
            throw new InvalidOperationException("The overlay window is bound to another settings object.");
        }

        if (_window is null)
        {
            _window = new OverlayWindow(settings);
            _window.Closed += OnWindowClosed;
        }

        _window.ShowOverlay();
        return _window;
    }

    public void Hide() => _window?.HideOverlay();

    /// <summary>
    /// Closes the window on its own thread. Never blocks: the container may be disposed off the UI thread while the UI
    /// thread waits for shutdown, and once the dispatcher has shut down the window is already gone.
    /// </summary>
    public void Dispose()
    {
        OverlayWindow? window = _window;
        _window = null;
        if (window is null)
        {
            return;
        }

        if (window.Dispatcher.CheckAccess())
        {
            window.Close();
        }
        else if (!window.Dispatcher.HasShutdownStarted)
        {
            _ = window.Dispatcher.InvokeAsync(window.Close);
        }
    }

    /// <summary>A window closed by someone else is forgotten, so the next <see cref="Show"/> creates a fresh one.</summary>
    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not OverlayWindow window)
        {
            return;
        }

        window.Closed -= OnWindowClosed;
        if (ReferenceEquals(_window, window))
        {
            _window = null;
        }
    }
}

/// <summary>Registers the overlay window service; it creates nothing until the overlay is first shown.</summary>
public sealed class OverlayWindowModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<OverlayWindowService>();
    }
}
