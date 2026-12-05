using Velopack;

namespace SubFloat.App.Infrastructure.Updates;

/// <summary>Code that must run before anything else at process start.</summary>
public interface IStartupHook
{
    void Run(IReadOnlyList<string> args);
}

/// <summary>
/// Velopack's startup hook: handles the installer's install/update/uninstall callbacks (which exit the process when
/// they apply) and otherwise returns at once. v0.1 ships no update check (DECISIONS: "no network by default"): nothing
/// here or elsewhere creates an update manager, and automatic apply of a downloaded update is off.
/// </summary>
public sealed class VelopackStartupHook : IStartupHook
{
    public void Run(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        VelopackApp.Build()
            .SetArgs([.. args])
            .SetAutoApplyOnStartup(false)
            .Run();
    }
}
