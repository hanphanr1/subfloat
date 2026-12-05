using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text.Json;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Tests.Infrastructure;
using Xunit;

namespace SubFloat.App.Tests.Hosting;

/// <summary>
/// Runs the built <c>SubFloat.exe</c> (copied next to the tests by the project reference). Windows only: the app needs
/// the Windows desktop runtime. Every wait is bounded.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(NetworkTelemetry))]
public sealed class AppProcessWindowsTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string AppExe
    {
        get
        {
            string exe = Path.Combine(AppContext.BaseDirectory, "SubFloat.exe");
            Assert.True(File.Exists(exe), $"SubFloat.exe not found next to the tests ({AppContext.BaseDirectory})");
            return exe;
        }
    }

    private static Process Start(params string[] args)
    {
        var info = new ProcessStartInfo(AppExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("could not start the app");
    }

    private static async Task<(int Code, string Out, string Error)> RunToEnd(params string[] args)
    {
        using Process process = Start(args);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Bound);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await stdout, await stderr);
    }

    [Fact]
    public async Task Version_prints_the_version_and_exits_0()
    {
        (int code, string output, _) = await RunToEnd("--version");

        Assert.Equal(0, code);
        Assert.StartsWith("SubFloat ", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Self_test_exits_0_with_the_ram_light_runtime_and_writes_no_files()
    {
        string data = _temp.Combine("data");

        (int code, string output, string error) = await RunToEnd("--self-test", "--data-dir", data);

        Assert.True(code == 0, output + error);
        Assert.Contains("self-test: runtime ok (server GC False, conserve memory 9, retain VM false)", output, StringComparison.Ordinal);
        Assert.Contains("self-test: passed", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public async Task A_missing_option_value_exits_2()
    {
        (int code, _, string error) = await RunToEnd("--data-dir");

        Assert.Equal(2, code);
        Assert.Contains("--data-dir", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_launch_signals_the_running_instance_and_exits_0()
    {
        string data = _temp.Combine("data");
        string log = Path.Combine(data, "logs", RollingFileLogSink.FileName);
        using Process first = Start("--data-dir", data);
        try
        {
            Assert.True(await WaitForLogLine(log, " started ("), "the first instance did not start:\n" + ReadShared(log));
            first.Refresh();
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Idle first instance: working set {first.WorkingSet64 / (1024 * 1024)} MB, private {first.PrivateMemorySize64 / (1024 * 1024)} MB");

            (int code, _, _) = await RunToEnd("--data-dir", data);

            Assert.Equal(0, code);
            Assert.False(first.HasExited, "the first instance must keep running");
            Assert.True(await WaitForLogLine(log, "Activation requested by another launch."), "no activation logged:\n" + ReadShared(log));
        }
        finally
        {
            if (!first.HasExited)
            {
                first.Kill(entireProcessTree: true);
                first.WaitForExit(Bound);
            }
        }
    }

    [Fact]
    public void The_app_runtime_config_selects_the_ram_light_gc()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "SubFloat.runtimeconfig.json");
        using JsonDocument config = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement properties = config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");

        Assert.Equal(9, properties.GetProperty("System.GC.ConserveMemory").GetInt32());
        Assert.False(properties.GetProperty("System.GC.RetainVM").GetBoolean());
        Assert.False(properties.GetProperty("System.GC.Server").GetBoolean());
    }

    private static async Task<bool> WaitForLogLine(string path, string text)
    {
        // Test-only bounded wait on a file the app writes.
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < Bound)
        {
            if (ReadShared(path).Contains(text, StringComparison.Ordinal))
            {
                return true;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        return false;
    }

    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
