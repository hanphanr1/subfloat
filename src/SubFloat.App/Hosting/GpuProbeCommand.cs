using System.IO;
using SubFloat.Core.Settings;

namespace SubFloat.App.Hosting;

/// <summary>
/// <c>--probe-gpu</c>: the app starts itself with this option so a broken GPU driver can only crash the child process
/// (SPEC §8 risk 6). This build has no GPU runtime wired yet, so it reports <see cref="GpuProbeResult.Unknown"/>; the
/// GPU item replaces <see cref="ShellEntryServices.ProbeGpu"/> with the real probe.
/// </summary>
public static class GpuProbeCommand
{
    public static int Run(TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.WriteLine($$"""{"result":"{{GpuProbeResult.Unknown}}","detail":"no GPU runtime in this build"}""");
        return ShellExitCodes.Ok;
    }
}
