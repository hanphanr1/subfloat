using SubFloat.App.Infrastructure.ConsoleOutput;
using SubFloat.App.Infrastructure.SingleInstance;
using SubFloat.App.Infrastructure.Updates;

namespace SubFloat.App.Hosting;

/// <summary>Process entry point (replaces the generated WPF <c>Main</c> so the installer hook runs first).</summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args) => ShellEntry.Run(args, new ShellEntryServices
    {
        ApplicationDirectory = AppContext.BaseDirectory,
        Version = AppVersion.Current,
        GetOut = ParentConsole.Out,
        GetError = ParentConsole.Error,
        StartupHook = new VelopackStartupHook(),
        ModuleAssemblies = [typeof(Program).Assembly],
        CreateInstanceGate = static key => new NamedInstanceGate(key),
        RunUi = AppRunner.Run,
        EnforceRuntimeSettings = true,
    });
}
