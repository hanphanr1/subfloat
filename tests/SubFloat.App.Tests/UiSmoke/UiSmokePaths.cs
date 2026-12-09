using System.IO;
using SubFloat.App.Tests.Design;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>Canonical output paths for LC-40 UI smoke artifacts and fixtures.</summary>
internal static class UiSmokePaths
{
    public const string OutputDirEnvVar = "SUBFLOAT_UI_SMOKE_DIR";

    public static string ArtifactsRoot
    {
        get
        {
            string? envDir = Environment.GetEnvironmentVariable(OutputDirEnvVar);
            if (!string.IsNullOrWhiteSpace(envDir))
            {
                return Path.GetFullPath(envDir.Trim());
            }

            return Path.Combine(DesignTestPaths.FindRepoRoot(), "artifacts", "ui-smoke");
        }
    }

    public static string ScreenshotsDir => Path.Combine(ArtifactsRoot, "screenshots");

    public static string FramesDir => Path.Combine(ArtifactsRoot, "frames");

    public static string CaptureMethodFile => Path.Combine(ArtifactsRoot, "capture-method.txt");

    public static string RamMetricsFile => Path.Combine(ArtifactsRoot, "ram-metrics.json");

    public static string OverlayModesDemoGifFile => Path.Combine(ArtifactsRoot, UiSmokeManifest.OverlayModesDemoGifFileName);

    public static string AppExePath => Path.Combine(AppContext.BaseDirectory, "SubFloat.exe");

    public static string ResolveSpeechFixture(string fileName = "en_weather_forecast.wav")
    {
        string copied = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Speech", fileName);
        if (File.Exists(copied))
        {
            return copied;
        }

        string repo = Path.Combine(DesignTestPaths.FindRepoRoot(), "tests", "fixtures", "speech", fileName);
        if (File.Exists(repo))
        {
            return repo;
        }

        throw new FileNotFoundException($"Synthetic speech fixture '{fileName}' not found.", copied);
    }

    public static void EnsureOutputDirectories()
    {
        Directory.CreateDirectory(ArtifactsRoot);
        Directory.CreateDirectory(ScreenshotsDir);
        Directory.CreateDirectory(FramesDir);
    }
}
