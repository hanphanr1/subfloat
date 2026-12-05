using SubFloat.Audio.Windows.Process;
using Xunit;

namespace SubFloat.App.Tests.Audio.Process;

public sealed class ProcessLoopbackCapabilityTests
{
    [Theory]
    [InlineData(6, 1, 7601, true, ProcessLoopbackSupportStatus.Unsupported)]   // Windows 7
    [InlineData(6, 3, 9600, true, ProcessLoopbackSupportStatus.Unsupported)]   // Windows 8.1
    [InlineData(10, 0, 10240, true, ProcessLoopbackSupportStatus.Unsupported)] // Windows 10 1507
    [InlineData(10, 0, 17763, true, ProcessLoopbackSupportStatus.Unsupported)] // Windows 10 1809
    [InlineData(10, 0, 18362, true, ProcessLoopbackSupportStatus.Unsupported)] // Windows 10 1903
    [InlineData(10, 0, 18363, true, ProcessLoopbackSupportStatus.Unsupported)] // Windows 10 1909
    [InlineData(10, 0, 19040, true, ProcessLoopbackSupportStatus.Unsupported)] // Build boundary - 1
    [InlineData(10, 0, 19041, true, ProcessLoopbackSupportStatus.Supported)]   // Windows 10 2004 (min supported)
    [InlineData(10, 0, 19045, true, ProcessLoopbackSupportStatus.Supported)]   // Windows 10 22H2
    [InlineData(10, 0, 20348, true, ProcessLoopbackSupportStatus.Supported)]   // Windows Server 2022
    [InlineData(10, 0, 22000, true, ProcessLoopbackSupportStatus.Supported)]   // Windows 11 21H2
    [InlineData(10, 0, 22621, true, ProcessLoopbackSupportStatus.Supported)]   // Windows 11 22H2
    [InlineData(10, 0, 22631, true, ProcessLoopbackSupportStatus.Supported)]   // Windows 11 23H2
    [InlineData(10, 0, 26100, true, ProcessLoopbackSupportStatus.Supported)]   // Windows 11 24H2
    [InlineData(10, 1, 0, true, ProcessLoopbackSupportStatus.Supported)]       // Future minor
    [InlineData(11, 0, 0, true, ProcessLoopbackSupportStatus.Supported)]       // Future major
    [InlineData(10, 0, 22621, false, ProcessLoopbackSupportStatus.Unsupported)] // Non-Windows host
    public void Capability_matrix_matches_minimum_supported_build_19041(
        int major,
        int minor,
        int build,
        bool isWindows,
        ProcessLoopbackSupportStatus expected)
    {
        var version = new Version(major, minor, build, 0);

        ProcessLoopbackCapability result = ProcessLoopbackCapabilities.Check(version, isWindows);

        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == ProcessLoopbackSupportStatus.Supported, result.IsSupported);
        Assert.Equal(19041, ProcessLoopbackCapabilities.MinimumSupportedBuild);
        Assert.Equal(ProcessLoopbackCapabilities.MinimumSupportedBuild, result.MinimumSupportedBuild);
        Assert.Equal(version, result.DetectedOsVersion);

        if (expected == ProcessLoopbackSupportStatus.Supported)
        {
            Assert.Null(result.UnsupportedReason);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(result.UnsupportedReason));
            Assert.Contains("19041", result.UnsupportedReason, StringComparison.Ordinal);
            Assert.DoesNotContain("20348", result.UnsupportedReason, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("20348", ProcessLoopbackCapabilities.UnsupportedFixText, StringComparison.Ordinal);
    }

    [Fact]
    public void Null_os_version_or_missing_build_component_reports_unsupported()
    {
        ProcessLoopbackCapability nullVersion = ProcessLoopbackCapabilities.Check(null, isWindows: true);
        Assert.Equal(ProcessLoopbackSupportStatus.Unsupported, nullVersion.Status);
        Assert.False(nullVersion.IsSupported);
        Assert.False(string.IsNullOrWhiteSpace(nullVersion.UnsupportedReason));

        // Version(10, 0) has Build == -1.
        ProcessLoopbackCapability noBuild = ProcessLoopbackCapabilities.Check(new Version(10, 0), isWindows: true);
        Assert.Equal(ProcessLoopbackSupportStatus.Unsupported, noBuild.Status);
        Assert.False(noBuild.IsSupported);
    }

    [Fact]
    public void TryCreate_returns_typed_unsupported_result_on_older_build_without_opening_handles()
    {
        var backend = new FakeProcessLoopbackBackend
        {
            Capability = ProcessLoopbackCapabilities.Check(new Version(10, 0, 18363, 0), isWindows: true),
        };

        ProcessAudioSourceCreationResult result = ProcessAudioSource.TryCreate(
            backend,
            targetProcessId: 4242,
            targetProcessName: "sample-player");

        Assert.Equal(ProcessAudioSourceCreationStatus.Unsupported, result.Status);
        Assert.False(result.IsSupported);
        Assert.Null(result.Source);
        Assert.Equal(ProcessLoopbackSupportStatus.Unsupported, result.Capability.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Capability.UnsupportedReason));
        Assert.Equal(0, backend.WatchAttachCalls);
        Assert.Equal(0, backend.OpenCalls);
    }

    [Fact]
    public async Task TryCreate_returns_created_source_on_supported_build()
    {
        var backend = new FakeProcessLoopbackBackend
        {
            Capability = ProcessLoopbackCapabilities.Check(new Version(10, 0, 19041, 0), isWindows: true),
        };

        ProcessAudioSourceCreationResult result = ProcessAudioSource.TryCreate(
            backend,
            targetProcessId: 4242,
            targetProcessName: "sample-player");

        Assert.Equal(ProcessAudioSourceCreationStatus.Created, result.Status);
        Assert.True(result.IsSupported);
        Assert.NotNull(result.Source);
        await using ProcessAudioSource source = result.Source!;
        Assert.Equal(4242, source.TargetProcessId);
        Assert.Equal("sample-player", source.TargetProcessName);
        Assert.Equal(ProcessAudioSourceState.Idle, source.State);
    }
}
