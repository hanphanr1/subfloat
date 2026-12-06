using System.ComponentModel;
using System.Windows;
using Microsoft.Win32;
using SubFloat.App.Design;

namespace SubFloat.App.Features.Tray;

/// <summary>Reports whether the Windows taskbar uses a light background so tray icons pick matching contrast.</summary>
public interface ITaskbarThemeSource : IDisposable
{
    bool IsLightTaskbar { get; }

    event EventHandler? Changed;
}

/// <summary>
/// Event-driven Windows taskbar theme monitor backed by <c>SystemUsesLightTheme</c>,
/// <see cref="SystemEvents.UserPreferenceChanged"/> and <see cref="SystemParameters.StaticPropertyChanged"/>.
/// Zero polling timers; lazy subscription only when <see cref="Start"/> is called.
/// </summary>
internal sealed class WindowsTaskbarThemeSource : ITaskbarThemeSource
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string SystemUsesLightThemeValue = "SystemUsesLightTheme";

    private readonly Lock gate = new();
    private bool isLightTaskbar;
    private bool started;
    private bool disposed;

    public WindowsTaskbarThemeSource()
    {
    }

    public event EventHandler? Changed;

    public bool IsLightTaskbar
    {
        get
        {
            lock (gate)
            {
                return isLightTaskbar;
            }
        }
    }

    public void Start()
    {
        lock (gate)
        {
            if (started || disposed)
            {
                return;
            }

            started = true;
            isLightTaskbar = ReadIsLightTaskbar();
        }

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    }

    public void Dispose()
    {
        bool wasStarted;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            wasStarted = started;
            started = false;
        }

        if (wasStarted)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General
            or UserPreferenceCategory.Color
            or UserPreferenceCategory.VisualStyle)
        {
            Refresh();
        }
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(SystemParameters.HighContrast), StringComparison.Ordinal))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        bool next = ReadIsLightTaskbar();
        bool changed = false;
        lock (gate)
        {
            if (disposed || next == isLightTaskbar)
            {
                return;
            }

            isLightTaskbar = next;
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool ReadIsLightTaskbar()
    {
        if (SystemParameters.HighContrast)
        {
            System.Windows.Media.Color bg = SystemColors.WindowColor;
            return ColorContrast.RelativeLuminance(new SrgbColor(bg.A, bg.R, bg.G, bg.B)) > 0.5;
        }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
            object? value = key?.GetValue(SystemUsesLightThemeValue);
            return value is int intValue && intValue != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
