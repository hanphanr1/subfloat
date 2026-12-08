using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using Xunit;

namespace SubFloat.App.Tests.Controller;

public sealed class ProcessPowerThrottlingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Disable_and_restore_pass_expected_masks_and_are_idempotent()
    {
        List<(uint ControlMask, uint StateMask)> calls = [];
        var throttling = new WindowsProcessPowerThrottling(
            logger: null,
            applyState: (control, state) =>
            {
                calls.Add((control, state));
                return true;
            });

        // Restoring when already default is a no-op.
        throttling.RestoreDefault();
        Assert.Empty(calls);

        throttling.DisableThrottling();
        throttling.DisableThrottling();
        Assert.Equal([(WindowsProcessPowerThrottling.ExecutionSpeedFlag, 0u)], calls);

        throttling.RestoreDefault();
        throttling.RestoreDefault();
        Assert.Equal(
            [
                (WindowsProcessPowerThrottling.ExecutionSpeedFlag, 0u),
                (0u, 0u),
            ],
            calls);
    }

    [Fact]
    public void Failures_are_logged_once_and_never_thrown()
    {
        var logger = new RecordingLogger();
        var failing = new WindowsProcessPowerThrottling(logger, static (_, _) => false);
        failing.DisableThrottling();
        failing.DisableThrottling();
        Assert.Single(logger.Warnings);

        var throwLogger = new RecordingLogger();
        var throwing = new WindowsProcessPowerThrottling(throwLogger, static (_, _) => throw new EntryPointNotFoundException("SetProcessInformation"));
        throwing.DisableThrottling();
        throwing.DisableThrottling();
        Assert.Single(throwLogger.Warnings);
    }

    [Fact]
    public async Task AppController_disables_throttling_on_start_and_resume_and_restores_on_pause_and_stop()
    {
        List<string> events = [];
        var throttling = new FakePowerThrottling(events);
        await using var rig = new ControllerRig(powerThrottling: throttling);

        await rig.StartListeningAsync();
        Assert.Equal(["disable"], events);

        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(["disable", "restore"], events);

        await rig.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(["disable", "restore", "disable"], events);

        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(["disable", "restore", "disable", "restore"], events);
    }

    private sealed class FakePowerThrottling(List<string> events) : IProcessPowerThrottling
    {
        public void DisableThrottling() => events.Add("disable");

        public void RestoreDefault() => events.Add("restore");
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
