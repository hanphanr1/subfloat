using System.ComponentModel;
using System.Windows;
using Microsoft.Win32;
using SubFloat.App.Design;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Shell;

/// <summary>WPF dispatcher adapter; falls back to inline execution when running headlessly (e.g. --self-test).</summary>
public sealed class WpfUiDispatcher : IUiDispatcher
{
    public bool CheckAccess()
    {
        Application? app = Application.Current;
        return app is null || app.Dispatcher.CheckAccess();
    }

    public void InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Application? app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _ = app.Dispatcher.BeginInvoke(action);
    }
}

/// <summary>
/// Applies Dark, Light, and High-Contrast dictionaries live to <see cref="Application.Resources"/> and
/// reacts to Windows system theme / high-contrast changes with zero polling timers.
/// </summary>
public sealed class WpfThemeApplier : IThemeApplier, IDisposable
{
    private readonly IUiDispatcher _dispatcher;
    private readonly Lock _gate = new();
    private ThemePreference _preference = ThemePreference.Dark;
    private ResolvedTheme _current = ResolvedTheme.Dark;
    private bool _disposed;

    public WpfThemeApplier(IUiDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public ResolvedTheme CurrentTheme
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event EventHandler<ResolvedTheme>? ThemeChanged;

    public ResolvedTheme Apply(ThemePreference preference)
    {
        lock (_gate)
        {
            _preference = preference;
        }

        if (Application.Current is null)
        {
            ResolvedTheme headless = ThemeResolver.Resolve(preference, isSystemHighContrast: false, isSystemLight: false);
            UpdateCurrent(headless);
            return headless;
        }

        if (_dispatcher.CheckAccess())
        {
            return ApplyOnUiThread(preference);
        }

        ResolvedTheme predicted = ThemeResolver.Resolve(preference, isSystemHighContrast: false, isSystemLight: false);
        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                ApplyOnUiThread(preference);
            }
        });
        return predicted;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    private ResolvedTheme ApplyOnUiThread(ThemePreference preference)
    {
        Application? app = Application.Current;
        ResolvedTheme resolved = app is null
            ? ThemeResolver.Resolve(preference, isSystemHighContrast: false, isSystemLight: false)
            : ThemeManager.ResolveCurrent(preference);

        if (app is not null)
        {
            ThemeManager.ApplyTo(app.Resources, resolved);
        }

        UpdateCurrent(resolved);
        return resolved;
    }

    private void UpdateCurrent(ResolvedTheme resolved)
    {
        bool changed;
        lock (_gate)
        {
            changed = _current != resolved;
            _current = resolved;
        }

        if (changed)
        {
            ThemeChanged?.Invoke(this, resolved);
        }
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility))
        {
            return;
        }

        ThemePreference preference;
        lock (_gate)
        {
            preference = _preference;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                ApplyOnUiThread(preference);
            }
        });
    }
}

/// <summary>WPF clipboard adapter; never throws if another process holds the clipboard lock.</summary>
public sealed class WpfClipboardService : IClipboardService
{
    public bool TrySetText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>Disposes page content and any <see cref="IDisposable"/> <see cref="FrameworkElement.DataContext"/>.</summary>
internal static class WpfContentDisposer
{
    public static void DisposeContent(object? content)
    {
        if (content is FrameworkElement element)
        {
            object? dataContext = element.DataContext;
            element.DataContext = null;
            if (dataContext is IDisposable disposableVm && !ReferenceEquals(dataContext, content))
            {
                disposableVm.Dispose();
            }
        }

        if (content is IDisposable disposableContent)
        {
            disposableContent.Dispose();
        }
    }
}

/// <summary>Adapts a WPF <see cref="MainWindow"/> to <see cref="IMainWindowHost"/>.</summary>
internal sealed class WpfMainWindowHost : IMainWindowHost
{
    private readonly MainWindow _window;

    public WpfMainWindowHost(MainWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.Closing += OnWindowClosing;
    }

    public bool IsVisible => _window.IsVisible;

    public event EventHandler<WindowClosingRequest>? ClosingRequested;

    public void Show()
    {
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Show();
        _window.Activate();
    }

    public void Activate()
    {
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    public void Hide() => _window.Hide();

    public void CloseForShutdown()
    {
        _window.Closing -= OnWindowClosing;
        _window.Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        var request = new WindowClosingRequest();
        ClosingRequested?.Invoke(this, request);
        e.Cancel = request.Cancel;
    }
}
