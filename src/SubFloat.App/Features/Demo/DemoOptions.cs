using SubFloat.App.Hosting;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Options parsed for <c>--demo</c> sessions. Inactive (zero overhead) unless <see cref="CommandLineOptions.Demo"/> is true.
/// Real on-device ASR is always the default; scripted fallback captions require explicit opt-in via
/// <see cref="ScriptedAsrFlag"/> or <see cref="ScriptedAsrEnvVar"/> so missing or corrupt models are never masked.
/// </summary>
public sealed record DemoOptions(
    bool Enabled,
    string? SourcePath,
    bool AutoExitOnComplete,
    bool AllowScriptedFallback)
{
    public const string AutoExitFlag = "--demo-auto-exit";
    public const string ScriptedAsrFlag = "--demo-scripted-asr";
    public const string ScriptedAsrEnvVar = "SUBFLOAT_DEMO_SCRIPTED_ASR";

    public static DemoOptions Disabled { get; } = new(false, null, false, false);

    public static DemoOptions FromLaunch(
        CommandLineOptions options,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Demo)
        {
            return Disabled;
        }

        bool autoExit = false;
        bool allowScriptedFallback = false;

        foreach (string arg in options.Unrecognized)
        {
            if (string.Equals(arg, AutoExitFlag, StringComparison.OrdinalIgnoreCase))
            {
                autoExit = true;
            }
            else if (string.Equals(arg, ScriptedAsrFlag, StringComparison.OrdinalIgnoreCase))
            {
                allowScriptedFallback = true;
            }
        }

        Func<string, string?> env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string? envFlag = env(ScriptedAsrEnvVar);
        if (string.Equals(envFlag, "1", StringComparison.Ordinal)
            || string.Equals(envFlag, "true", StringComparison.OrdinalIgnoreCase))
        {
            allowScriptedFallback = true;
        }

        return new DemoOptions(
            Enabled: true,
            SourcePath: options.DemoSource,
            AutoExitOnComplete: autoExit,
            AllowScriptedFallback: allowScriptedFallback);
    }
}
