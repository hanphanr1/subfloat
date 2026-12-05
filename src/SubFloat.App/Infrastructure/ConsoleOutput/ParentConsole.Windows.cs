using System.IO;
using System.Runtime.InteropServices;

namespace SubFloat.App.Infrastructure.ConsoleOutput;

/// <summary>
/// The app is a windowed executable, so it has no console. For <c>--version</c>, <c>--self-test</c> and
/// <c>--probe-gpu</c> it writes to redirected output as is, or attaches to the console of the shell that started it.
/// </summary>
public static class ParentConsole
{
    private const int AttachParentProcess = -1;
    private static int _attached;

    public static TextWriter Out()
    {
        Attach();
        return System.Console.Out;
    }

    public static TextWriter Error()
    {
        Attach();
        return System.Console.Error;
    }

    private static void Attach()
    {
        if (Interlocked.Exchange(ref _attached, 1) == 0 && OperatingSystem.IsWindows()
            && (!System.Console.IsOutputRedirected || !System.Console.IsErrorRedirected))
        {
            _ = AttachConsole(AttachParentProcess);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);
}
