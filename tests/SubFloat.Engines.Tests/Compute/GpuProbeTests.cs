using System.ComponentModel;
using SubFloat.Core.Settings;
using SubFloat.Engines.Compute;
using SubFloat.Engines.Tests.Translation.Remote;
using Xunit;

namespace SubFloat.Engines.Tests.Compute;

public sealed class GpuProbeTests
{
    [Fact]
    public async Task Zero_exit_code_returns_passed_with_sanitized_summary()
    {
        var time = new FakeTimeProvider();
        var runner = new FakeGpuProbeProcessRunner((_, _) =>
            Task.FromResult(new GpuProbeProcessResult(
                GpuProbeExitCodes.Success,
                StandardOutput: "some noise\nSUBFLOAT_GPU_PROBE_OK:Vulkan  (Adapter\t1\x07)\r\nignored trailing line\n")));

        var probe = new GpuProbe(
            runner,
            new GpuProbeOptions { ExecutablePath = "SubFloat.exe" },
            time);

        GpuProbeOutcome outcome = await probe.RunAsync(TestContext.Current.CancellationToken);

        Assert.True(outcome.Passed);
        Assert.Equal(GpuProbeOutcomeKind.Passed, outcome.Kind);
        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal("Vulkan (Adapter 1)", outcome.Detail);
        Assert.Equal(0, time.ActiveTimerCount);
        Assert.NotNull(runner.LastStartInfo);
        Assert.Equal("SubFloat.exe", runner.LastStartInfo.ExecutablePath);
        Assert.Equal([GpuProbeOptions.ProbeArgument], runner.LastStartInfo.Arguments);

        GpuProbeRecord record = outcome.ToRecord("v1:fp");
        Assert.Equal(GpuProbeResult.Passed, record.Result);
        Assert.Equal("v1:fp", record.RuntimeFingerprint);
    }

    [Fact]
    public async Task Overlong_success_summary_is_capped_to_max_detail_length()
    {
        var time = new FakeTimeProvider();
        string longDevice = new('A', 400);
        var runner = new FakeGpuProbeProcessRunner((_, _) =>
            Task.FromResult(new GpuProbeProcessResult(
                GpuProbeExitCodes.Success,
                StandardOutput: $"{GpuProbeOptions.SuccessLinePrefix}{longDevice}\n")));

        var probe = new GpuProbe(
            runner,
            new GpuProbeOptions { ExecutablePath = "SubFloat.exe", MaxDetailLength = 64 },
            time);

        GpuProbeOutcome outcome = await probe.RunAsync(TestContext.Current.CancellationToken);

        Assert.True(outcome.Passed);
        Assert.Equal(64, outcome.Detail.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("{\"result\":\"Unknown\",\"detail\":\"no GPU runtime in this build\"}")]
    [InlineData("SUBFLOAT_GPU_PROBE_OK:   ")]
    [InlineData("SUBFLOAT_GPU_PROBE_OK:\x07\t")]
    public async Task Exit_zero_without_valid_success_marker_returns_failed_and_never_passes(string? stdout)
    {
        var time = new FakeTimeProvider();
        var runner = new FakeGpuProbeProcessRunner((_, _) =>
            Task.FromResult(new GpuProbeProcessResult(
                GpuProbeExitCodes.Success,
                StandardOutput: stdout)));

        var probe = new GpuProbe(
            runner,
            new GpuProbeOptions { ExecutablePath = "SubFloat.exe" },
            time);

        GpuProbeOutcome outcome = await probe.RunAsync(TestContext.Current.CancellationToken);

        Assert.False(outcome.Passed);
        Assert.Equal(GpuProbeOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(GpuProbeExitCodes.Success, outcome.ExitCode);
        Assert.Contains("did not confirm", outcome.Detail, StringComparison.OrdinalIgnoreCase);

        GpuProbeRecord record = outcome.ToRecord("v1:fp");
        Assert.Equal(GpuProbeResult.Failed, record.Result);
    }

    [Theory]
    [InlineData(GpuProbeExitCodes.UnsupportedPlatform)]
    [InlineData(GpuProbeExitCodes.RuntimeMissing)]
    [InlineData(GpuProbeExitCodes.LibraryLoadFailed)]
    [InlineData(GpuProbeExitCodes.NoGpuDevice)]
    [InlineData(GpuProbeExitCodes.NativeRuntimeConflict)]
    [InlineData(GpuProbeExitCodes.ProbeError)]
    [InlineData(GpuProbeExitCodes.VulkanDriverMissing)]
    public async Task Known_non_zero_exit_codes_return_failed_without_leaking_stderr(int exitCode)
    {
        var time = new FakeTimeProvider();
        var runner = new FakeGpuProbeProcessRunner((_, _) =>
            Task.FromResult(new GpuProbeProcessResult(
                exitCode,
                StandardError: "internal-driver-diagnostic: secret-stderr-detail")));

        var probe = new GpuProbe(
            runner,
            new GpuProbeOptions { ExecutablePath = "SubFloat.exe" },
            time);

        GpuProbeOutcome outcome = await probe.RunAsync(TestContext.Current.CancellationToken);

        Assert.False(outcome.Passed);
        Assert.Equal(GpuProbeOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(exitCode, outcome.ExitCode);
        Assert.DoesNotContain("secret-stderr-detail", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Detail));

        GpuProbeRecord record = outcome.ToRecord("v1:fp");
        Assert.Equal(GpuProbeResult.Failed, record.Result);
    }

    [Theory]
    [InlineData(-1073741819)] // 0xC0000005 access violation
    [InlineData(-1073740791)] // 0xC0000409 stack buffer overrun
    [InlineData(139)]         // SIGSEGV
    [InlineData(1)]
    public async Task Unexpected_non_zero_exit_code_is_classified_as_crash_and_records_failed(int exitCode)
    {
        var time = new FakeTimeProvider();
        var runner = new FakeGpuProbeProcessRunner((_, _) =>
            Task.FromResult(new GpuProbeProcessResult(exitCode)));

        var probe = new GpuProbe(
            runner,
            new GpuProbeOptions { ExecutablePath = "SubFloat.exe" },
            time);

        GpuProbeOutcome outcome = await probe.RunAsync(TestContext.Current.CancellationToken);

        Assert.False(outcome.Passed);
        Assert.Equal(GpuProbeOutcomeKind.Crashed, outcome.Kind);
        Assert.Equal(exitCode, outcome.ExitCode);
        Assert.Contains("exit", outcome.Detail, StringComparison.OrdinalIgnoreCase);

        GpuProbeRecord record = outcome.ToRecord("v1:fp");
        Assert.Equal(GpuProbeResult.Failed, record.Result);
    }

    [Fact]
    public async Task Probe_timeout_uses_time_provider_cancels_child_and_returns_timed_out()
    {
        var time = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool childCancellationObserved = false;

        var runner = new FakeGpuProbeProcessRunner(async (_, ct) =>
        {
            started.TrySetResult();
            var tcs = new TaskCompletionSource<GpuProbeProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration reg = ct.Register(() =>
            {
                childCancellationObserved = true;
                tcs.TrySetCanceled(ct);
            });
            return await tcs.Task.ConfigureAwait(false);
        });

        var probe = new GpuProbe(
            runner,
            new GpuProbeOptions
            {
                ExecutablePath = "SubFloat.exe",
                Timeout = TimeSpan.FromSeconds(10),
            },
            time);

        Task<GpuProbeOutcome> runTask = probe.RunAsync(TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await time.WaitForActiveTimerAsync(cancellationToken: TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(runTask.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(1));
        GpuProbeOutcome outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(childCancellationObserved);
        Assert.False(outcome.Passed);
        Assert.Equal(GpuProbeOutcomeKind.TimedOut, outcome.Kind);
        Assert.Null(outcome.ExitCode);
        Assert.Contains("timed out", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, time.ActiveTimerCount);

        GpuProbeRecord record = outcome.ToRecord("v1:fp");
        Assert.Equal(GpuProbeResult.Failed, record.Result);
    }

    [Fact]
    public async Task Process_launch_exception_returns_crashed_outcome_without_throwing()
    {
        var time = new FakeTimeProvider();
        var runner = new FakeGpuProbeProcessRunner((_, _) =>
            Task.FromException<GpuProbeProcessResult>(new Win32Exception("Missing executable")));

        var probe = new GpuProbe(
            runner,
            new GpuProbeOptions { ExecutablePath = "SubFloat.exe" },
            time);

        GpuProbeOutcome outcome = await probe.RunAsync(TestContext.Current.CancellationToken);

        Assert.False(outcome.Passed);
        Assert.Equal(GpuProbeOutcomeKind.Crashed, outcome.Kind);
        Assert.Null(outcome.ExitCode);
        Assert.Equal(GpuProbeResult.Failed, outcome.ToRecord("v1:fp").Result);
    }

    [Fact]
    public async Task Real_process_runner_handles_zero_exit_nonzero_exit_and_timeout_cleanly()
    {
        using var testCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testCts.CancelAfter(TimeSpan.FromSeconds(20));

        var runner = new ProcessGpuProbeRunner();
        string dotnetPath = Environment.ProcessPath ?? "dotnet";

        // 1. Exit 0 using dotnet --version (if running under dotnet host; if apphost, use "dotnet").
        string hostExe = Path.GetFileNameWithoutExtension(dotnetPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? dotnetPath
            : "dotnet";

        GpuProbeProcessResult ok = await runner.RunAsync(
            new GpuProbeProcessStartInfo(hostExe, ["--version"]),
            testCts.Token);
        Assert.Equal(0, ok.ExitCode);

        // 2. Non-zero exit code.
        GpuProbeProcessResult fail = await runner.RunAsync(
            new GpuProbeProcessStartInfo(hostExe, ["--nonexistent-subfloat-probe-flag"]),
            testCts.Token);
        Assert.NotEqual(0, fail.ExitCode);

        // 3. Timeout kills a real sleeping child process promptly.
        GpuProbeProcessStartInfo sleepStart = OperatingSystem.IsWindows()
            ? new GpuProbeProcessStartInfo("cmd.exe", ["/c", "ping -n 30 127.0.0.1 >nul"])
            : new GpuProbeProcessStartInfo("/bin/sh", ["-c", "sleep 30"]);

        var realProbe = new GpuProbe(
            runner,
            new GpuProbeOptions
            {
                ExecutablePath = sleepStart.ExecutablePath,
                Arguments = sleepStart.Arguments,
                Timeout = TimeSpan.FromMilliseconds(200),
            },
            TimeProvider.System);

        GpuProbeOutcome timedOut = await realProbe.RunAsync(testCts.Token);
        Assert.Equal(GpuProbeOutcomeKind.TimedOut, timedOut.Kind);
        Assert.False(timedOut.Passed);
    }

    [Fact]
    public async Task Real_process_runner_bounds_post_exit_pipe_reads_when_grandchild_holds_pipes_open()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var testCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testCts.CancelAfter(TimeSpan.FromSeconds(15));

        var runner = new ProcessGpuProbeRunner();
        var probe = new GpuProbe(
            runner,
            new GpuProbeOptions
            {
                ExecutablePath = "/bin/sh",
                Arguments = ["-c", "sleep 30 & exit 0"],
                Timeout = TimeSpan.FromMilliseconds(200),
            },
            TimeProvider.System);

        GpuProbeOutcome outcome = await probe.RunAsync(testCts.Token);

        Assert.Equal(GpuProbeOutcomeKind.TimedOut, outcome.Kind);
        Assert.False(outcome.Passed);
        Assert.Equal(GpuProbeResult.Failed, outcome.ToRecord("v1:fp").Result);
    }
}
