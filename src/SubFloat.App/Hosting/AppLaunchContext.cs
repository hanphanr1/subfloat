using SubFloat.Core.Settings;

namespace SubFloat.App.Hosting;

/// <summary>What every feature module may read while registering services: the parsed options and the data folders.</summary>
/// <param name="Options">Parsed command line.</param>
/// <param name="Paths">Data folders (not created yet; features create what they write to, when they write).</param>
/// <param name="Version">Informational version of the app.</param>
public sealed record AppLaunchContext(CommandLineOptions Options, AppPaths Paths, string Version)
{
    /// <summary>Leaves the folder paths out (they contain the user name).</summary>
    public override string ToString() => $"Options=({Options}), DataMode={Paths.Mode}, Version={Version}";
}
