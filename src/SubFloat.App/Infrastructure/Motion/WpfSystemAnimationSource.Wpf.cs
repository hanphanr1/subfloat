using System.ComponentModel;
using System.Windows;

namespace SubFloat.App.Infrastructure.Motion;

/// <summary>
/// Reads Windows' "Show animations" through <see cref="SystemParameters.ClientAreaAnimation"/> and listens for
/// <see cref="SystemParameters.StaticPropertyChanged"/> (raised from <c>WM_SETTINGCHANGE</c>; nothing is polled).
/// </summary>
public sealed class WpfSystemAnimationSource : ISystemAnimationSource, IDisposable
{
    private int _disposed;

    public WpfSystemAnimationSource() => SystemParameters.StaticPropertyChanged += OnStaticPropertyChanged;

    public event EventHandler? Changed;

    public bool AnimationsEnabled => SystemParameters.ClientAreaAnimation;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            SystemParameters.StaticPropertyChanged -= OnStaticPropertyChanged;
        }
    }

    private void OnStaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(SystemParameters.ClientAreaAnimation))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
