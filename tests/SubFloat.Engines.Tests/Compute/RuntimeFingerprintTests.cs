using SubFloat.Engines.Compute;
using Xunit;

namespace SubFloat.Engines.Tests.Compute;

public sealed class RuntimeFingerprintTests
{
    [Fact]
    public void Fingerprint_is_deterministic_opaque_and_changes_on_any_input_change()
    {
        var baseline = new RuntimeFingerprintInputs(
            AppVersion: "0.1.0",
            WhisperAssemblyVersion: "1.9.1.0",
            OsDescription: "win-x64|10.0.22631",
            VulkanRuntimeStamp: "whisper.dll:485376:638000000000000000",
            GpuDriverStamp: "vulkan-1.dll:1.3.280|driver:32.0.15.6094");

        string fp1 = ComputeRuntimeFingerprint.Compute(baseline);
        string fp2 = ComputeRuntimeFingerprint.Compute(baseline);

        Assert.Equal(fp1, fp2);
        Assert.StartsWith("v1:", fp1, StringComparison.Ordinal);
        Assert.Equal(3 + 32, fp1.Length);
        Assert.DoesNotContain("vulkan-1.dll", fp1, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0.1.0", fp1, StringComparison.OrdinalIgnoreCase);

        Assert.NotEqual(fp1, ComputeRuntimeFingerprint.Compute(baseline with { AppVersion = "0.1.1" }));
        Assert.NotEqual(fp1, ComputeRuntimeFingerprint.Compute(baseline with { WhisperAssemblyVersion = "1.9.2.0" }));
        Assert.NotEqual(fp1, ComputeRuntimeFingerprint.Compute(baseline with { OsDescription = "win-x64|10.0.26100" }));
        Assert.NotEqual(fp1, ComputeRuntimeFingerprint.Compute(baseline with { VulkanRuntimeStamp = "missing" }));
        Assert.NotEqual(fp1, ComputeRuntimeFingerprint.Compute(baseline with { GpuDriverStamp = "vulkan-1.dll:1.3.290|driver:32.0.15.6603" }));
    }

    [Fact]
    public void RuntimeFingerprintProvider_produces_valid_fingerprint_without_throwing()
    {
        var provider = new RuntimeFingerprintProvider();
        string fp = provider.GetFingerprint();

        Assert.StartsWith("v1:", fp, StringComparison.Ordinal);
        Assert.Equal(3 + 32, fp.Length);
    }

    [Fact]
    public void VulkanRuntimeLocator_detects_missing_and_present_windows_vulkan_binaries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"subfloat-vk-locator-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.False(VulkanRuntimeLocator.IsWindowsVulkanRuntimePresent(tempDir));
            Assert.Equal("missing", VulkanRuntimeLocator.ComputeRuntimeStamp(tempDir));

            string vulkanDir = Path.Combine(tempDir, "runtimes", "vulkan", "win-x64");
            Directory.CreateDirectory(vulkanDir);
            string[] allFive =
            [
                "whisper.dll",
                "ggml-whisper.dll",
                "ggml-base-whisper.dll",
                "ggml-cpu-whisper.dll",
                "ggml-vulkan-whisper.dll",
            ];

            // Partial install (missing any of the 5 Vulkan DLLs) must report false.
            for (int i = 0; i < allFive.Length - 1; i++)
            {
                File.WriteAllBytes(Path.Combine(vulkanDir, allFive[i]), [(byte)(i + 1), 2, 3, 4]);
                Assert.False(VulkanRuntimeLocator.IsWindowsVulkanRuntimePresent(tempDir));
            }

            File.WriteAllBytes(Path.Combine(vulkanDir, allFive[^1]), [5, 6, 7, 8, 9]);
            Assert.True(VulkanRuntimeLocator.IsWindowsVulkanRuntimePresent(tempDir));

            string stamp1 = VulkanRuntimeLocator.ComputeRuntimeStamp(tempDir);
            Assert.NotEqual("missing", stamp1);

            File.WriteAllBytes(Path.Combine(vulkanDir, "ggml-base-whisper.dll"), [9, 8, 7, 6, 5, 4]);
            string stamp2 = VulkanRuntimeLocator.ComputeRuntimeStamp(tempDir);
            Assert.NotEqual(stamp1, stamp2);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Display_adapter_stamp_supports_slots_beyond_0007_and_tracks_vulkan_driver_file_changes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"subfloat-vk-icd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string icdPath = Path.Combine(tempDir, "adapter-icd.json");
            File.WriteAllText(icdPath, "{\"file_format_version\":\"1.0.0\"}");

            string stampA = RuntimeFingerprintProvider.FormatDisplayAdapterStamp(
                "0012",
                "32.0.15.6094",
                "8-14-2025",
                [icdPath]);
            string stampB = RuntimeFingerprintProvider.FormatDisplayAdapterStamp(
                "0012",
                "32.0.15.6094",
                "8-14-2025",
                [icdPath]);
            Assert.Equal(stampA, stampB);

            // Different slot (> 0007) or VulkanDriverName file change alters the stamp.
            string stampOtherSlot = RuntimeFingerprintProvider.FormatDisplayAdapterStamp(
                "0013",
                "32.0.15.6094",
                "8-14-2025",
                [icdPath]);
            Assert.NotEqual(stampA, stampOtherSlot);

            File.WriteAllText(icdPath, "{\"file_format_version\":\"1.0.0\",\"ICD\":{\"library_path\":\"vk.dll\"}}");
            string stampUpdatedIcd = RuntimeFingerprintProvider.FormatDisplayAdapterStamp(
                "0012",
                "32.0.15.6094",
                "8-14-2025",
                [icdPath]);
            Assert.NotEqual(stampA, stampUpdatedIcd);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Linux_test_output_does_not_pull_windows_vulkan_natives()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string depsJsonPath = Path.Combine(AppContext.BaseDirectory, "SubFloat.Engines.Tests.deps.json");
        Assert.True(File.Exists(depsJsonPath), $"Expected dependency manifest at '{depsJsonPath}'.");
        string depsJson = File.ReadAllText(depsJsonPath);
        Assert.DoesNotContain("Whisper.net.Runtime.Vulkan", depsJson, StringComparison.OrdinalIgnoreCase);

        var env = new DefaultGpuEnvironment();
        Assert.False(env.IsPlatformSupported);
        Assert.False(env.IsVulkanRuntimePresent);
    }
}
