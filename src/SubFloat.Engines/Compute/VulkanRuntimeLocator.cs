using System.Globalization;
using System.Runtime.InteropServices;

namespace SubFloat.Engines.Compute;

/// <summary>Describes whether the current host platform and packaged binaries can run Vulkan GPU acceleration.</summary>
public interface IGpuEnvironment
{
    /// <summary><see langword="true"/> on supported Windows x64 hosts.</summary>
    bool IsPlatformSupported { get; }

    /// <summary><see langword="true"/> when the required Whisper Vulkan native binaries are present next to the application.</summary>
    bool IsVulkanRuntimePresent { get; }
}

/// <summary>Default host environment check for v0.1 Windows x64 Vulkan support.</summary>
public sealed class DefaultGpuEnvironment : IGpuEnvironment
{
    private readonly string _baseDirectory;

    public DefaultGpuEnvironment(string? baseDirectory = null)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory;
    }

    public bool IsPlatformSupported
        => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public bool IsVulkanRuntimePresent
        => IsPlatformSupported && VulkanRuntimeLocator.IsWindowsVulkanRuntimePresent(_baseDirectory);
}

/// <summary>Locates and stamps the Windows Vulkan Whisper.net native libraries.</summary>
public static class VulkanRuntimeLocator
{
    private static readonly string[] RequiredWindowsFiles =
    [
        "whisper.dll",
        "ggml-whisper.dll",
        "ggml-base-whisper.dll",
        "ggml-cpu-whisper.dll",
        "ggml-vulkan-whisper.dll",
    ];

    public static string GetWindowsVulkanDirectory(string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        return Path.Combine(baseDirectory, "runtimes", "vulkan", "win-x64");
    }

    public static bool IsWindowsVulkanRuntimePresent(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return false;
        }

        string dir = GetWindowsVulkanDirectory(baseDirectory);
        for (int i = 0; i < RequiredWindowsFiles.Length; i++)
        {
            if (!File.Exists(Path.Combine(dir, RequiredWindowsFiles[i])))
            {
                return false;
            }
        }

        return true;
    }

    public static string ComputeRuntimeStamp(string baseDirectory)
    {
        if (!IsWindowsVulkanRuntimePresent(baseDirectory))
        {
            return "missing";
        }

        string dir = GetWindowsVulkanDirectory(baseDirectory);
        var parts = new string[RequiredWindowsFiles.Length];
        for (int i = 0; i < RequiredWindowsFiles.Length; i++)
        {
            string fileName = RequiredWindowsFiles[i];
            var info = new FileInfo(Path.Combine(dir, fileName));
            parts[i] = string.Create(
                CultureInfo.InvariantCulture,
                $"{fileName}:{info.Length}:{info.LastWriteTimeUtc.Ticks}");
        }

        return string.Join('|', parts);
    }
}
