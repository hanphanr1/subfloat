using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace SubFloat.Engines.Compute;

/// <summary>
/// Spawns the isolated GPU probe executable using <see cref="ProcessStartInfo.ArgumentList"/> (no shell),
/// drains redirected stdout/stderr with a strict memory cap, and kills the entire process tree on timeout or cancellation.
/// </summary>
public sealed class ProcessGpuProbeRunner : IGpuProbeProcessRunner
{
    private const int MaxCapturedChars = 2048;
    private const int DrainChunkChars = 512;
    private static readonly TimeSpan KillCleanupWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DrainCleanupWait = TimeSpan.FromMilliseconds(250);

    private readonly TimeProvider _timeProvider;

    public ProcessGpuProbeRunner(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<GpuProbeProcessResult> RunAsync(
        GpuProbeProcessStartInfo startInfo,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentException.ThrowIfNullOrWhiteSpace(startInfo.ExecutablePath);
        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = startInfo.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!string.IsNullOrWhiteSpace(startInfo.WorkingDirectory))
        {
            psi.WorkingDirectory = startInfo.WorkingDirectory;
        }

        if (startInfo.Arguments is not null)
        {
            for (int i = 0; i < startInfo.Arguments.Count; i++)
            {
                psi.ArgumentList.Add(startInfo.Arguments[i]);
            }
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start the GPU probe child process.");
        }

        // Drain stdout and stderr concurrently with a bounded buffer so a noisy native driver
        // can neither deadlock on a full pipe nor allocate unbounded memory.
        Task<string> stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxCapturedChars);
        Task<string> stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedChars);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            await WaitBrieflyAfterKillAsync(process, stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return new GpuProbeProcessResult(process.ExitCode, stdout, stderr);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder(Math.Min(maxChars, 256));
        char[] buffer = new char[DrainChunkChars];
        while (true)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (IOException)
            {
                break;
            }

            if (read <= 0)
            {
                break;
            }

            int remaining = maxChars - sb.Length;
            if (remaining > 0)
            {
                sb.Append(buffer, 0, Math.Min(read, remaining));
            }
        }

        return sb.ToString();
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
        catch (NotSupportedException)
        {
        }
    }

    private async Task WaitBrieflyAfterKillAsync(Process process, Task stdoutTask, Task stderrTask)
    {
        try
        {
            using var cleanupCts = new CancellationTokenSource(KillCleanupWait, _timeProvider);
            await process.WaitForExitAsync(cleanupCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        try
        {
            using var drainCts = new CancellationTokenSource(DrainCleanupWait, _timeProvider);
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(drainCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}
