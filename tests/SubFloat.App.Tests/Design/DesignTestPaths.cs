using System.IO;
using System.Runtime.CompilerServices;

namespace SubFloat.App.Tests.Design;

internal static class DesignTestPaths
{
    public static string FindRepoRoot([CallerFilePath] string callerPath = "")
    {
        foreach (string? candidate in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory(),
                     Path.GetDirectoryName(callerPath),
                 })
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
            {
                continue;
            }

            DirectoryInfo? dir = new(candidate);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SubFloat.slnx")))
            {
                dir = dir.Parent;
            }

            if (dir is not null)
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing SubFloat.slnx.");
    }

    public static string AppRoot => Path.Combine(FindRepoRoot(), "src", "SubFloat.App");

    public static string DesignDir => Path.Combine(AppRoot, "Design");

    public static string AssetsDir => Path.Combine(AppRoot, "Assets");

    public static string FontsDir => Path.Combine(AssetsDir, "Fonts");

    public static string IconsDir => Path.Combine(AssetsDir, "Icons");

    public static string AppXamlPath => Path.Combine(AppRoot, "App.xaml");
}
