using System.Globalization;
using System.Text;

namespace SubFloat.Engines.Compute;

/// <summary>
/// Executes the out-of-process Vulkan GPU probe with deterministic <see cref="TimeProvider"/> timeouts.
/// A native driver crash, non-zero exit code, launch error, or timeout always produces a non-passing
/// <see cref="GpuProbeOutcome"/> and never leaves GPU enabled.
/// </summary>
public sealed class GpuProbe : IGpuProbe
{
    private static readonly string[] DefaultArguments = [GpuProbeOptions.ProbeArgument];

    private readonly IGpuProbeProcessRunner _runner;
    private readonly GpuProbeOptions _options;
    private readonly TimeProvider _timeProvider;

    public GpuProbe(
        IGpuProbeProcessRunner? runner = null,
        GpuProbeOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _runner = runner ?? new ProcessGpuProbeRunner();
        _options = options ?? new GpuProbeOptions();
        _options.Validate();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<GpuProbeOutcome> RunAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        long startedTicks = _timeProvider.GetTimestamp();
        string? executablePath = string.IsNullOrWhiteSpace(_options.ExecutablePath)
            ? Environment.ProcessPath
            : _options.ExecutablePath.Trim();

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return new GpuProbeOutcome(
                GpuProbeOutcomeKind.Crashed,
                ExitCode: null,
                Detail: "GPU probe executable path could not be resolved.",
                ProbedAt: _timeProvider.GetUtcNow(),
                Duration: _timeProvider.GetElapsedTime(startedTicks));
        }

        IReadOnlyList<string> args = _options.Arguments is { Count: > 0 }
            ? _options.Arguments
            : DefaultArguments;

        var startInfo = new GpuProbeProcessStartInfo(executablePath, args, _options.WorkingDirectory);

        using var timeoutCts = new CancellationTokenSource(_options.Timeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        GpuProbeProcessResult result;
        try
        {
            result = await _runner.RunAsync(startInfo, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            TimeSpan elapsed = _timeProvider.GetElapsedTime(startedTicks);
            string detail = FormatTimeoutDetail(_options.Timeout);
            return new GpuProbeOutcome(
                GpuProbeOutcomeKind.TimedOut,
                ExitCode: null,
                Detail: detail,
                ProbedAt: _timeProvider.GetUtcNow(),
                Duration: elapsed);
        }
        catch (Exception)
        {
            TimeSpan elapsed = _timeProvider.GetElapsedTime(startedTicks);
            return new GpuProbeOutcome(
                GpuProbeOutcomeKind.Crashed,
                ExitCode: null,
                Detail: "GPU probe child process failed to start.",
                ProbedAt: _timeProvider.GetUtcNow(),
                Duration: elapsed);
        }

        DateTimeOffset probedAt = _timeProvider.GetUtcNow();
        TimeSpan duration = _timeProvider.GetElapsedTime(startedTicks);

        if (result.ExitCode == GpuProbeExitCodes.Success)
        {
            if (TryExtractSuccessDetail(result.StandardOutput, _options.MaxDetailLength, out string summary))
            {
                return new GpuProbeOutcome(
                    GpuProbeOutcomeKind.Passed,
                    ExitCode: GpuProbeExitCodes.Success,
                    Detail: summary,
                    ProbedAt: probedAt,
                    Duration: duration);
            }

            return new GpuProbeOutcome(
                GpuProbeOutcomeKind.Failed,
                ExitCode: GpuProbeExitCodes.Success,
                Detail: "GPU probe did not confirm a Vulkan device.",
                ProbedAt: probedAt,
                Duration: duration);
        }

        if (GpuProbeExitCodes.IsKnownFailureCode(result.ExitCode))
        {
            return new GpuProbeOutcome(
                GpuProbeOutcomeKind.Failed,
                ExitCode: result.ExitCode,
                Detail: GpuProbeExitCodes.Describe(result.ExitCode),
                ProbedAt: probedAt,
                Duration: duration);
        }

        return new GpuProbeOutcome(
            GpuProbeOutcomeKind.Crashed,
            ExitCode: result.ExitCode,
            Detail: GpuProbeExitCodes.FormatCrashDetail(result.ExitCode),
            ProbedAt: probedAt,
            Duration: duration);
    }

    internal static string SanitizeText(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxLength <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        bool pendingSpace = false;

        for (int i = 0; i < raw.Length && sb.Length < maxLength; i++)
        {
            char c = raw[i];
            if (char.IsControl(c))
            {
                if (c is '\t' or '\r' or '\n')
                {
                    pendingSpace = sb.Length > 0;
                }

                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                if (sb.Length + 1 >= maxLength)
                {
                    break;
                }

                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static bool TryExtractSuccessDetail(string? stdout, int maxLength, out string detail)
    {
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            ReadOnlySpan<char> remaining = stdout.AsSpan();
            while (!remaining.IsEmpty)
            {
                int newline = remaining.IndexOfAny('\r', '\n');
                ReadOnlySpan<char> line = newline >= 0 ? remaining[..newline] : remaining;
                remaining = newline >= 0 ? remaining[(newline + 1)..] : ReadOnlySpan<char>.Empty;

                ReadOnlySpan<char> trimmed = line.Trim();
                if (trimmed.StartsWith(GpuProbeOptions.SuccessLinePrefix.AsSpan(), StringComparison.Ordinal))
                {
                    string rawPayload = trimmed[GpuProbeOptions.SuccessLinePrefix.Length..].ToString();
                    string sanitized = SanitizeText(rawPayload, maxLength);
                    if (sanitized.Length > 0)
                    {
                        detail = sanitized;
                        return true;
                    }
                }
            }
        }

        detail = string.Empty;
        return false;
    }

    private static string FormatTimeoutDetail(TimeSpan timeout)
    {
        double seconds = timeout.TotalSeconds;
        if (seconds >= 1.0 && Math.Abs(seconds - Math.Round(seconds)) < 0.001)
        {
            return string.Create(CultureInfo.InvariantCulture, $"GPU probe timed out after {(int)Math.Round(seconds)} s.");
        }

        return string.Create(CultureInfo.InvariantCulture, $"GPU probe timed out after {(int)Math.Ceiling(timeout.TotalMilliseconds)} ms.");
    }
}
