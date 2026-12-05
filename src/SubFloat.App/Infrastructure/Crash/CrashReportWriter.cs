using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using SubFloat.App.Infrastructure.Diagnostics;
using SubFloat.App.Infrastructure.Logging;

namespace SubFloat.App.Infrastructure.Crash;

/// <summary>
/// Writes <c>crash-&lt;UTC time&gt;.txt</c> into the logs folder: build, OS, runtime, process figures and the redacted
/// exception chain (<see cref="ExceptionText"/>). A report never contains transcript text, <see cref="Exception.Data"/>,
/// settings, secrets, folder paths or the user or machine name. Only the newest <see cref="MaxReports"/> are kept.
/// </summary>
public sealed class CrashReportWriter
{
    public const int MaxReports = 10;
    private const string Prefix = "crash-";

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string? _directory;
    private readonly string _version;
    private readonly LogRedactor _redactor;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    public CrashReportWriter(string directory, string version, LogRedactor redactor, TimeProvider time)
        : this(version, redactor, time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
    }

    private CrashReportWriter(string version, LogRedactor redactor, TimeProvider time)
    {
        _version = version ?? string.Empty;
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>A writer that renders reports but never writes them (the headless self-test touches no disk).</summary>
    public static CrashReportWriter Discarding(string version, LogRedactor redactor, TimeProvider time) => new(version, redactor, time);

    /// <summary>Builds the report text (also used for "copy details").</summary>
    public string Render(Exception exception, string source, bool isTerminating)
    {
        ArgumentNullException.ThrowIfNull(exception);
        CultureInfo inv = CultureInfo.InvariantCulture;
        var text = new StringBuilder(2048);
        text.AppendLine("SubFloat crash report")
            .Append("Time (UTC): ").AppendLine(_time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", inv))
            .Append("Version: ").AppendLine(_version)
            .Append("Source: ").AppendLine(source)
            .Append("Terminating: ").AppendLine(isTerminating ? "yes" : "no")
            .Append("OS: ").Append(RuntimeInformation.OSDescription).Append(" (").Append(RuntimeInformation.OSArchitecture).AppendLine(")")
            .Append("Runtime: ").Append(RuntimeInformation.FrameworkDescription).Append(" (").Append(RuntimeInformation.ProcessArchitecture).AppendLine(")")
            .Append("Process: ").AppendLine(ProcessFigures(inv))
            .AppendLine()
            .AppendLine(ExceptionText.Render(exception, _redactor));
        return text.ToString();
    }

    /// <returns>Path of the report, or <c>null</c> when it could not be (or is not to be) written. Never throws.</returns>
    public string? Write(Exception exception, string source, bool isTerminating)
    {
        if (_directory is not { } directory)
        {
            return null;
        }

        try
        {
            string report = Render(exception, source, isTerminating);
            lock (_gate)
            {
                Directory.CreateDirectory(directory);
                string stamp = _time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
                string path = Path.Combine(directory, $"{Prefix}{stamp}.txt");
                for (int n = 1; File.Exists(path); n++)
                {
                    path = Path.Combine(directory, $"{Prefix}{stamp}-{n}.txt");
                }

                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                using (var writer = new StreamWriter(stream, Utf8))
                {
                    writer.Write(report);
                }

                Prune(directory);
                return path;
            }
        }
        catch (Exception)
        {
            // The process may be going down; a failed report must not mask the original failure.
            return null;
        }
    }

    private static void Prune(string directory)
    {
        string[] reports = Directory.GetFiles(directory, Prefix + "*.txt");
        if (reports.Length <= MaxReports)
        {
            return;
        }

        Array.Sort(reports, static (a, b) => string.CompareOrdinal(ReportKey(a), ReportKey(b)));
        for (int i = 0; i < reports.Length - MaxReports; i++)
        {
            try
            {
                File.Delete(reports[i]);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Sorts <c>crash-T.txt</c> before <c>crash-T-1.txt</c> (plain name order would not).</summary>
    private static string ReportKey(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        int dash = name.Length > Prefix.Length + 19 ? Prefix.Length + 19 : -1;
        return dash > 0 && name[dash] == '-'
            ? name[..dash] + "|" + name[(dash + 1)..].PadLeft(6, '0')
            : name + "|000000";
    }

    private static string ProcessFigures(CultureInfo inv)
    {
        try
        {
            using Process self = Process.GetCurrentProcess();
            TimeSpan uptime = DateTime.Now - self.StartTime;
            return string.Create(inv, $"{(Environment.Is64BitProcess ? 64 : 32)}-bit, uptime {uptime.TotalSeconds:0} s, working set {self.WorkingSet64 / (1024 * 1024)} MB, managed heap {GC.GetTotalMemory(false) / (1024 * 1024)} MB, threads {self.Threads.Count}");
        }
        catch (Exception)
        {
            return "(unavailable)";
        }
    }
}
