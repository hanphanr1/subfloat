using System.IO;
using SubFloat.App.Features.Controller.Runtime;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Resolves the WAV clip used by <c>--demo [path]</c>. Prefers an explicit path; when omitted, checks the built-in
/// demo clip and synthetic speech fixtures copied next to the app or inside the repository checkout.
/// </summary>
public static class DemoSourceResolver
{
    public const string DefaultFixtureFileName = "en_weather_forecast.wav";

    public static string Resolve(string? requestedPath, string? baseDirectory = null, string? currentDirectory = null)
    {
        string appBase = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        string cwd = string.IsNullOrWhiteSpace(currentDirectory) ? Directory.GetCurrentDirectory() : currentDirectory;

        if (!string.IsNullOrWhiteSpace(requestedPath))
        {
            string trimmed = requestedPath.Trim();
            if (Path.IsPathRooted(trimmed))
            {
                return Path.GetFullPath(trimmed);
            }

            string fromCwd = Path.GetFullPath(Path.Combine(cwd, trimmed));
            if (File.Exists(fromCwd))
            {
                return fromCwd;
            }

            string fromBase = Path.GetFullPath(Path.Combine(appBase, trimmed));
            return File.Exists(fromBase) ? fromBase : fromCwd;
        }

        string builtIn = Path.GetFullPath(Path.Combine(appBase, "Assets", "Demo", "demo.wav"));
        if (File.Exists(builtIn))
        {
            return builtIn;
        }

        string nextToBin = Path.GetFullPath(Path.Combine(appBase, "Fixtures", "Speech", DefaultFixtureFileName));
        if (File.Exists(nextToBin))
        {
            return nextToBin;
        }

        foreach (string probeRoot in new[] { appBase, cwd })
        {
            string? repoFixture = FindUpward(probeRoot, Path.Combine("tests", "fixtures", "speech", DefaultFixtureFileName));
            if (repoFixture is not null)
            {
                return repoFixture;
            }
        }

        return WindowsAudioSourceFactory.BuiltInDemoFile;
    }

    private static string? FindUpward(string startDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(startDirectory) || !Directory.Exists(startDirectory))
        {
            return null;
        }

        DirectoryInfo? dir = new(startDirectory);
        for (int depth = 0; dir is not null && depth < 12; depth++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }
}
