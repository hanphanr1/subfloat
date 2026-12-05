using SubFloat.Engines.Transcription;
using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Compute;

/// <summary>
/// Testable wrapper over <see cref="WhisperRuntimeConfigurator"/> so compute selection tests never mutate
/// process-global native runtime options.
/// </summary>
public interface IWhisperRuntimeControl
{
    RuntimeLibrary? LoadedLibrary { get; }

    bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary> order);
}

/// <summary>Default <see cref="IWhisperRuntimeControl"/> delegating directly to <see cref="WhisperRuntimeConfigurator"/>.</summary>
public sealed class WhisperRuntimeControl : IWhisperRuntimeControl
{
    public static WhisperRuntimeControl Default { get; } = new();

    private WhisperRuntimeControl()
    {
    }

    public RuntimeLibrary? LoadedLibrary => WhisperRuntimeConfigurator.LoadedLibrary;

    public bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary> order)
        => WhisperRuntimeConfigurator.ConfigureBeforeFirstLoad(order);
}
