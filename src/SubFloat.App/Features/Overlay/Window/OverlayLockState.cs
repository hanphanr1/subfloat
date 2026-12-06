using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// Locked (click-through, no frame) or unlocked (frame, drag, grips), stored in <see cref="OverlaySettings.Locked"/>.
/// <see cref="Changed"/> fires once per real change, after the settings are updated.
/// </summary>
/// <remarks>Not thread-safe: used on the UI thread. Persisting the settings is the owner's job.</remarks>
public sealed class OverlayLockState(OverlaySettings settings)
{
    private readonly OverlaySettings _settings = settings ?? throw new ArgumentNullException(nameof(settings));

    /// <summary>Raised with the new lock state.</summary>
    public event EventHandler<bool>? Changed;

    public bool Locked => _settings.Locked;

    /// <returns><c>true</c> when the state changed.</returns>
    public bool Set(bool locked)
    {
        if (_settings.Locked == locked)
        {
            return false;
        }

        _settings.Locked = locked;
        Changed?.Invoke(this, locked);
        return true;
    }

    /// <returns>The new state.</returns>
    public bool Toggle()
    {
        Set(!Locked);
        return Locked;
    }
}
