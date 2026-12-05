using System.IO;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.SingleInstance;
using SubFloat.App.Infrastructure.Updates;
using SubFloat.App.Tests.Infrastructure;
using Xunit;

namespace SubFloat.App.Tests.Hosting;

public sealed class ShellEntryTests : IDisposable
{
    private readonly TestTempDirectory _temp = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private readonly RecordingHook _hook = new();
    private readonly List<FakeGate> _gates = [];
    private bool _otherInstanceRunning;
    private int _uiRuns;
    private int _probeRuns;

    public void Dispose()
    {
        _out.Dispose();
        _error.Dispose();
        _temp.Dispose();
    }

    private ShellEntryServices Services() => new()
    {
        ApplicationDirectory = _temp.Combine("app"),
        Version = "9.8.7-test",
        GetOut = () => _out,
        GetError = () => _error,
        StartupHook = _hook,
        ModuleAssemblies = [typeof(DiscoverableTestModule).Assembly],
        CreateInstanceGate = key =>
        {
            var gate = new FakeGate(key, isPrimary: !_otherInstanceRunning);
            _gates.Add(gate);
            return gate;
        },
        RunUi = (context, gate) =>
        {
            _uiRuns++;
            Assert.True(gate.IsPrimary);
            return 0;
        },
        ProbeGpu = output =>
        {
            _probeRuns++;
            return 0;
        },
    };

    private string DataDir => _temp.Combine("data");

    [Fact]
    public void The_installer_hook_runs_first_with_the_raw_arguments()
    {
        ShellEntry.Run(["--version", "--some-installer-hook"], Services());

        Assert.Equal(["--version", "--some-installer-hook"], _hook.Args);
    }

    [Fact]
    public void Version_prints_the_version_and_exits_0_without_starting_anything()
    {
        int code = ShellEntry.Run(["--version"], Services());

        Assert.Equal(ShellExitCodes.Ok, code);
        Assert.Contains("9.8.7-test", _out.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, _uiRuns);
        Assert.Empty(_gates);
    }

    [Fact]
    public void Bad_arguments_exit_2_with_a_message_on_stderr()
    {
        int code = ShellEntry.Run(["--data-dir"], Services());

        Assert.Equal(ShellExitCodes.BadArguments, code);
        Assert.Contains("--data-dir", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, _uiRuns);
    }

    [Fact]
    public void Self_test_exits_0_and_writes_nothing_to_the_data_folder()
    {
        int code = ShellEntry.Run(["--self-test", "--data-dir", DataDir], Services());

        Assert.True(code == ShellExitCodes.Ok, _out.ToString() + _error.ToString());
        Assert.Contains("self-test: passed", _out.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(DataDir));
        Assert.Equal(0, _uiRuns);
        Assert.Empty(_gates);
    }

    [Fact]
    public void Self_test_builds_features_that_use_shell_services_and_still_writes_no_files()
    {
        int code = ShellEntry.Run(["--self-test", "--data-dir", DataDir], Services());

        Assert.True(code == ShellExitCodes.Ok, _out.ToString() + _error.ToString());
        Assert.Contains("self-test: modules ok (3 modules, 3 pages)", _out.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_temp.Path));
    }

    [Fact]
    public void An_invalid_data_dir_path_exits_2_with_a_message_instead_of_throwing()
    {
        int code = ShellEntry.Run(["--data-dir", "bad\0path"], Services());

        Assert.Equal(ShellExitCodes.BadArguments, code);
        Assert.StartsWith("SubFloat: ", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, _uiRuns);
        Assert.Empty(_gates);
    }

    [Fact]
    public void Self_test_does_not_need_the_single_instance_lock()
    {
        _otherInstanceRunning = true;

        Assert.Equal(ShellExitCodes.Ok, ShellEntry.Run(["--self-test", "--data-dir", DataDir], Services()));
    }

    [Fact]
    public void An_enforced_runtime_check_fails_in_a_host_without_the_app_gc_settings()
    {
        // The test host does not carry the app's runtime config, so enforcement must fail here (and pass in the app).
        ShellEntryServices services = Services() with { EnforceRuntimeSettings = true };

        int code = ShellEntry.Run(["--self-test", "--data-dir", DataDir], services);

        Assert.Equal(ShellExitCodes.Failure, code);
        Assert.Contains("self-test: runtime FAILED", _out.ToString(), StringComparison.Ordinal);
        Assert.Contains("self-test: failed", _out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Probe_gpu_runs_only_the_probe()
    {
        int code = ShellEntry.Run(["--probe-gpu"], Services());

        Assert.Equal(ShellExitCodes.Ok, code);
        Assert.Equal(1, _probeRuns);
        Assert.Equal(0, _uiRuns);
        Assert.Empty(_gates);
    }

    [Fact]
    public void The_first_instance_runs_the_ui_and_releases_the_gate_afterwards()
    {
        int code = ShellEntry.Run(["--data-dir", DataDir], Services());

        Assert.Equal(ShellExitCodes.Ok, code);
        Assert.Equal(1, _uiRuns);
        FakeGate gate = Assert.Single(_gates);
        Assert.True(gate.Disposed);
        Assert.StartsWith("SubFloat-", gate.Key, StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_instance_signals_the_first_and_exits_0_without_ui()
    {
        _otherInstanceRunning = true;

        int code = ShellEntry.Run(["--data-dir", DataDir], Services());

        Assert.Equal(ShellExitCodes.Ok, code);
        Assert.Equal(0, _uiRuns);
        FakeGate gate = Assert.Single(_gates);
        Assert.Equal(1, gate.Signals);
        Assert.True(gate.Disposed);
    }

    [Fact]
    public void The_gate_is_released_even_when_the_ui_throws()
    {
        ShellEntryServices services = Services() with { RunUi = (_, _) => throw new InvalidOperationException("ui failed") };

        Assert.Throws<InvalidOperationException>(() => ShellEntry.Run(["--data-dir", DataDir], services));
        Assert.True(Assert.Single(_gates).Disposed);
    }

    [Fact]
    public void A_failing_installer_hook_does_not_stop_startup()
    {
        ShellEntryServices services = Services() with { StartupHook = new ThrowingHook() };

        Assert.Equal(ShellExitCodes.Ok, ShellEntry.Run(["--version"], services));
    }

    private sealed class RecordingHook : IStartupHook
    {
        public IReadOnlyList<string>? Args { get; private set; }

        public void Run(IReadOnlyList<string> args) => Args = args;
    }

    private sealed class ThrowingHook : IStartupHook
    {
        public void Run(IReadOnlyList<string> args) => throw new InvalidOperationException("hook failed");
    }

    private sealed class FakeGate(string key, bool isPrimary) : IInstanceGate
    {
        public string Key { get; } = key;

        public bool IsPrimary { get; } = isPrimary;

        public int Signals { get; private set; }

        public bool Disposed { get; private set; }

        public event EventHandler? ActivationRequested
        {
            add { }
            remove { }
        }

        public bool SignalPrimary()
        {
            Signals++;
            return !IsPrimary;
        }

        public void Dispose() => Disposed = true;
    }
}
