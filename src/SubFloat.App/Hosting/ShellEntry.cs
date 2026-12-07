using System.IO;
using System.Reflection;
using SubFloat.App.Infrastructure.SingleInstance;
using SubFloat.App.Infrastructure.Updates;
using SubFloat.Core.Settings;

namespace SubFloat.App.Hosting;

public static class ShellExitCodes
{
    public const int Ok = 0;
    public const int Failure = 1;
    public const int BadArguments = 2;
}

/// <summary>Everything <see cref="ShellEntry.Run"/> needs from the outside world; tests pass fakes.</summary>
public sealed record ShellEntryServices
{
    /// <summary>Folder of the executable (where <c>portable.flag</c> is looked for).</summary>
    public required string ApplicationDirectory { get; init; }

    public required string Version { get; init; }

    /// <summary>Standard output, fetched only when a command prints (a windowed app attaches a console first).</summary>
    public required Func<TextWriter> GetOut { get; init; }

    public required Func<TextWriter> GetError { get; init; }

    public required IStartupHook StartupHook { get; init; }

    /// <summary>Assemblies scanned for <see cref="IFeatureModule"/>s.</summary>
    public required IReadOnlyList<Assembly> ModuleAssemblies { get; init; }

    public required Func<string, IInstanceGate> CreateInstanceGate { get; init; }

    /// <summary>Runs the UI as the primary instance and returns the exit code.</summary>
    public required Func<AppLaunchContext, IInstanceGate, int> RunUi { get; init; }

    /// <summary>The self-test also requires the app's RAM-light GC settings (true in the real app).</summary>
    public bool EnforceRuntimeSettings { get; init; }

    /// <summary>Runs the GPU probe (<c>--probe-gpu</c>) and returns its exit code.</summary>
    public Func<TextWriter, int> ProbeGpu { get; init; } = GpuProbeCommand.Run;
}

/// <summary>
/// Process entry flow: installer hook → arguments → <c>--version</c> / <c>--probe-gpu</c> / <c>--self-test</c>
/// (headless, no single-instance lock) → single instance → UI. A later instance signals the running one and exits 0.
/// </summary>
public static class ShellEntry
{
    public static int Run(IReadOnlyList<string> args, ShellEntryServices services)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(services);

        try
        {
            services.StartupHook.Run(args);
        }
        catch (Exception ex)
        {
            // Not fatal: the app works without the installer integration (e.g. an unzipped portable build).
            services.GetError().WriteLine($"SubFloat: installer hook failed ({ex.GetType().Name}); continuing.");
        }

        CommandLineParseResult parsed = CommandLineParser.Parse(args);
        if (!parsed.Succeeded)
        {
            services.GetError().WriteLine($"SubFloat: {parsed.Error}");
            services.GetError().WriteLine("Options: --data-dir <folder>, --demo [file], --dump-asr-wav <file>, --self-test, --probe-gpu, --version");
            return ShellExitCodes.BadArguments;
        }

        CommandLineOptions options = parsed.Options!;
        switch (options.Command)
        {
            case ShellCommand.Version:
                services.GetOut().WriteLine($"SubFloat {services.Version}");
                return ShellExitCodes.Ok;
            case ShellCommand.ProbeGpu:
                return services.ProbeGpu(services.GetOut());
        }

        AppPaths paths;
        try
        {
            paths = AppPaths.Resolve(services.ApplicationDirectory, options.DataDir);
        }
        catch (InvalidOperationException ex)
        {
            services.GetError().WriteLine($"SubFloat: {ex.Message}");
            return ShellExitCodes.Failure;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            services.GetError().WriteLine($"SubFloat: --data-dir is not a valid folder path ({ex.Message})");
            return ShellExitCodes.BadArguments;
        }

        if (options.DumpAsrWav is not null)
        {
            try
            {
                string fullDumpPath = Path.GetFullPath(options.DumpAsrWav);
                options = options with { DumpAsrWav = fullDumpPath };
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                services.GetError().WriteLine($"SubFloat: {CommandLineParser.DumpAsrWav} is not a valid file path.");
                return ShellExitCodes.BadArguments;
            }
        }

        var context = new AppLaunchContext(options, paths, services.Version);
        if (options.Command == ShellCommand.SelfTest)
        {
            return SelfTest.Run(context, services.ModuleAssemblies, services.GetOut(), services.EnforceRuntimeSettings);
        }

        using IInstanceGate gate = services.CreateInstanceGate(InstanceKey.For(paths));
        if (!gate.IsPrimary)
        {
            gate.SignalPrimary();
            return ShellExitCodes.Ok;
        }

        return services.RunUi(context, gate);
    }
}
