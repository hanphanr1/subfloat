using System.Windows;

namespace SubFloat.App.Features.Setup;

/// <summary>Adapts a WPF <see cref="SetupWindow"/> to <see cref="ISetupWindowHost"/>.</summary>
internal sealed class WpfSetupWindowHost : ISetupWindowHost
{
    private readonly SetupWindow _window;

    public WpfSetupWindowHost(SetupWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.Closed += OnWindowClosed;
    }

    public bool IsVisible => _window.IsVisible;

    public event EventHandler? Closed;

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

    public void Close()
    {
        _window.Closed -= OnWindowClosed;
        _window.Close();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _window.Closed -= OnWindowClosed;
        Closed?.Invoke(this, EventArgs.Empty);
    }
}
