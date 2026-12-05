using SubFloat.Core.Settings;

namespace SubFloat.App.Infrastructure.Motion;

/// <summary>What an animation changes; reduced motion treats fades and movement differently (SPEC §5.1).</summary>
public enum MotionKind
{
    /// <summary>Opacity fades: kept, but at most <see cref="ReducedMotionService.MaxReducedFade"/>.</summary>
    Opacity,

    /// <summary>Movement and scaling (<c>RenderTransform</c>): instant under reduced motion.</summary>
    Transform,
}

/// <summary>Windows' "Show animations" switch.</summary>
public interface ISystemAnimationSource
{
    bool AnimationsEnabled { get; }

    /// <summary>Raised when <see cref="AnimationsEnabled"/> may have changed (event-driven; never polled).</summary>
    event EventHandler? Changed;
}

/// <summary>
/// Decides whether motion is reduced: the app setting (<see cref="ReducedMotionPreference"/>) wins, and
/// <see cref="ReducedMotionPreference.System"/> follows Windows' "Show animations". Animations ask
/// <see cref="Duration"/> for their length, so reduced motion is one switch for every storyboard.
/// </summary>
/// <remarks>Thread-safe. <see cref="Changed"/> is raised outside the lock, only when the effective state flips.</remarks>
public sealed class ReducedMotionService : IDisposable
{
    public static readonly TimeSpan MaxReducedFade = TimeSpan.FromMilliseconds(80);

    private readonly ISystemAnimationSource _system;
    private readonly Lock _gate = new();
    private ReducedMotionPreference _preference;
    private bool _reduced;
    private bool _disposed;

    public ReducedMotionService(ISystemAnimationSource system, ReducedMotionPreference preference = ReducedMotionPreference.System)
    {
        _system = system ?? throw new ArgumentNullException(nameof(system));
        _preference = preference;
        _reduced = Compute(preference, system.AnimationsEnabled);
        _system.Changed += OnSystemChanged;
    }

    /// <summary>Raised with the new value when the effective state changes.</summary>
    public event EventHandler<bool>? Changed;

    public bool IsReduced
    {
        get
        {
            lock (_gate)
            {
                return _reduced;
            }
        }
    }

    public ReducedMotionPreference Preference
    {
        get
        {
            lock (_gate)
            {
                return _preference;
            }
        }

        set
        {
            lock (_gate)
            {
                _preference = value;
            }

            Refresh();
        }
    }

    /// <summary>The duration to use for an animation designed as <paramref name="designed"/>.</summary>
    public TimeSpan Duration(TimeSpan designed, MotionKind kind)
    {
        if (!IsReduced)
        {
            return designed;
        }

        return kind == MotionKind.Opacity && designed > TimeSpan.Zero
            ? (designed < MaxReducedFade ? designed : MaxReducedFade)
            : TimeSpan.Zero;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _system.Changed -= OnSystemChanged;
    }

    private static bool Compute(ReducedMotionPreference preference, bool animationsEnabled) => preference switch
    {
        ReducedMotionPreference.On => true,
        ReducedMotionPreference.Off => false,
        _ => !animationsEnabled,
    };

    private void OnSystemChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        bool systemAnimations = _system.AnimationsEnabled;
        bool reduced;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            reduced = Compute(_preference, systemAnimations);
            if (reduced == _reduced)
            {
                return;
            }

            _reduced = reduced;
        }

        Changed?.Invoke(this, reduced);
    }
}
