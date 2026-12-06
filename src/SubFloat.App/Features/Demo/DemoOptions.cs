using SubFloat.App.Hosting;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Options parsed for <c>--demo</c> sessions. Inactive (zero overhead) unless <see cref="CommandLineOptions.Demo"/> is true.
/// </summary>
public sealed record DemoOptions(
    bool Enabled,
    string? SourcePath,
    bool AutoExitOnComplete,
    bool RequireRealAsr)
{
    public const string AutoExitFlag = "--demo-auto-exit";
    public const string RequireRealAsrFlag = "--demo-require-real-asr";
    public const string RequireRealAsrEnvVar = "SUBFLOAT_DEMO_REQUIRE_REAL_ASR";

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
        bool requireRealAsr = false;

        foreach (string arg in options.Unrecognized)
        {
            if (string.Equals(arg, AutoExitFlag, StringComparison.OrdinalIgnoreCase))
            {
                autoExit = true;
            }
            else if (string.Equals(arg, RequireRealAsrFlag, StringComparison.OrdinalIgnoreCase))
            {
                requireRealAsr = true;
            }
        }

        Func<string, string?> env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string? envFlag = env(RequireRealAsrEnvVar);
        if (string.Equals(envFlag, "1", StringComparison.Ordinal)
            || string.Equals(envFlag, "true", StringComparison.OrdinalIgnoreCase))
        {
            requireRealAsr = true;
        }

        return new DemoOptions(
            Enabled: true,
            SourcePath: options.DemoSource,
            AutoExitOnComplete: autoExit,
            RequireRealAsr: requireRealAsr);
    }
}
