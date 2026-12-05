using System.IO;
using Microsoft.Extensions.Logging;
using SubFloat.App.Infrastructure.Crash;
using SubFloat.App.Infrastructure.Logging;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure;

public sealed class CrashHandlerTests : IDisposable
{
    private const string Spoken = "the quick fox said hello";

    private readonly TestTempDirectory _temp = new();
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
    private readonly ListLogSink _sink = new();

    public void Dispose() => _temp.Dispose();

    private string LogDir => _temp.Combine("logs");

    private CrashReportWriter Writer() => new(LogDir, "1.2.3-test", new LogRedactor(), _time);

    private CrashHandler Handler() => new(
        Writer(),
        new RedactingLoggerProvider(_sink, new LogPrivacy(), new LogRedactor(), LogLevel.Information, _time).CreateLogger("SubFloat.Crash"),
        _time);

    private static Exception Thrown(Exception error)
    {
        try
        {
            throw error;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }

    [Fact]
    public void A_report_names_the_failure_and_the_build_but_holds_no_transcript_or_key()
    {
        var error = (InvalidOperationException)Thrown(new InvalidOperationException(
            $"decoder failed, server said Authorization: Bearer {LogRedactorTests.FakeKey}",
            new TimeoutException("inner timeout")));
        error.Data["transcript"] = Spoken;
        error.Data["lastLine"] = new TranscriptText(Spoken);

        string? path = Writer().Write(error, "AppDomain.UnhandledException", isTerminating: true);

        Assert.NotNull(path);
        string report = File.ReadAllText(path);
        Assert.Contains("1.2.3-test", report, StringComparison.Ordinal);
        Assert.Contains("AppDomain.UnhandledException", report, StringComparison.Ordinal);
        Assert.Contains(typeof(InvalidOperationException).FullName!, report, StringComparison.Ordinal);
        Assert.Contains(typeof(TimeoutException).FullName!, report, StringComparison.Ordinal);
        Assert.Contains(nameof(Thrown), report, StringComparison.Ordinal);
        Assert.DoesNotContain("quick fox", report, StringComparison.Ordinal);
        Assert.DoesNotContain(LogRedactorTests.FakeKey, report, StringComparison.Ordinal);
    }

    [Fact]
    public void A_report_does_not_contain_the_user_profile_or_data_paths()
    {
        string? path = Writer().Write(new InvalidOperationException("boom"), "test", isTerminating: false);

        string report = File.ReadAllText(path!);
        Assert.DoesNotContain(LogDir, report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.UserName, report, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reports_are_named_by_time_and_only_the_newest_are_kept()
    {
        CrashReportWriter writer = Writer();
        for (int i = 0; i < CrashReportWriter.MaxReports + 4; i++)
        {
            writer.Write(new InvalidOperationException($"failure {i}"), "test", isTerminating: false);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        string[] reports = Directory.GetFiles(LogDir, "crash-*.txt").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(CrashReportWriter.MaxReports, reports.Length);
        Assert.Contains($"failure {CrashReportWriter.MaxReports + 3}", File.ReadAllText(reports[^1]), StringComparison.Ordinal);
        Assert.StartsWith("crash-20261206-100004", Path.GetFileName(reports[0]), StringComparison.Ordinal);
    }

    [Fact]
    public void Two_reports_in_the_same_millisecond_do_not_overwrite_each_other()
    {
        CrashReportWriter writer = Writer();

        string? first = writer.Write(new InvalidOperationException("one"), "test", isTerminating: false);
        string? second = writer.Write(new InvalidOperationException("two"), "test", isTerminating: false);

        Assert.NotEqual(first, second);
        Assert.Equal(2, Directory.GetFiles(LogDir, "crash-*.txt").Length);
    }

    [Fact]
    public void An_unwritable_folder_returns_null_instead_of_throwing()
    {
        string blocker = _temp.Combine("blocker");
        File.WriteAllText(blocker, "a file where the folder should be");
        var writer = new CrashReportWriter(Path.Combine(blocker, "logs"), "1.0", new LogRedactor(), _time);

        Assert.Null(writer.Write(new InvalidOperationException("boom"), "test", isTerminating: true));
    }

    [Fact]
    public void An_unhandled_exception_writes_a_report_and_a_critical_log_line()
    {
        Handler().OnUnhandledException(new InvalidOperationException("fatal"), "AppDomain.UnhandledException", isTerminating: true);

        Assert.Single(Directory.GetFiles(LogDir, "crash-*.txt"));
        string line = Assert.Single(_sink.Lines);
        Assert.Contains(" CRT ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unobserved_task_exception_is_logged_without_a_crash_report()
    {
        Handler().OnUnobservedTaskException(new AggregateException(new InvalidOperationException("background failure")));

        Assert.False(Directory.Exists(LogDir) && Directory.GetFiles(LogDir, "crash-*.txt").Length > 0);
        Assert.Contains("background failure", Assert.Single(_sink.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public void A_ui_exception_keeps_the_app_running_and_writes_a_report()
    {
        bool keepRunning = Handler().OnUiThreadException(new InvalidOperationException("click handler failed"));

        Assert.True(keepRunning);
        Assert.Single(Directory.GetFiles(LogDir, "crash-*.txt"));
    }

    [Fact]
    public void A_burst_of_ui_exceptions_stops_the_app_instead_of_looping()
    {
        CrashHandler handler = Handler();

        bool[] results = Enumerable.Range(0, CrashHandler.UiBurstLimit + 1)
            .Select(_ => handler.OnUiThreadException(new InvalidOperationException("again")))
            .ToArray();

        Assert.All(results[..CrashHandler.UiBurstLimit], Assert.True);
        Assert.False(results[^1]);
    }

    [Fact]
    public void Ui_exceptions_spread_out_in_time_keep_the_app_running()
    {
        CrashHandler handler = Handler();

        for (int i = 0; i < CrashHandler.UiBurstLimit * 3; i++)
        {
            Assert.True(handler.OnUiThreadException(new InvalidOperationException("now and then")));
            _time.Advance(CrashHandler.UiBurstWindow);
        }
    }

    [Fact]
    public void Installing_and_removing_the_process_hooks_is_harmless()
    {
        using IDisposable hooks = Handler().Install();
    }

    [Fact]
    public void A_failure_raised_while_handling_a_failure_on_the_same_thread_is_not_handled_again()
    {
        var logger = new ReenteringLogger();
        var handler = new CrashHandler(Writer(), logger, _time);
        logger.Handler = handler;

        handler.OnUnhandledException(new InvalidOperationException("first"), "test", isTerminating: true);

        Assert.Equal(1, logger.Calls);
        Assert.Single(Directory.GetFiles(LogDir, "crash-*.txt"));
    }

    [Fact]
    public void A_ui_exception_raised_while_handling_one_still_counts_towards_the_burst()
    {
        var logger = new ReenteringLogger { ReenterOnUiThread = true };
        var handler = new CrashHandler(Writer(), logger, _time);
        logger.Handler = handler;

        Assert.True(handler.OnUiThreadException(new InvalidOperationException("click")));

        Assert.Equal(1, logger.Calls);
        Assert.Single(Directory.GetFiles(LogDir, "crash-*.txt"));
        // The nested failure was counted: two of the burst allowance are used.
        Assert.True(handler.OnUiThreadException(new InvalidOperationException("again")));
        Assert.False(handler.OnUiThreadException(new InvalidOperationException("and again")));
    }

    [Fact]
    public void Handling_works_again_after_a_reentrant_failure_was_skipped()
    {
        var logger = new ReenteringLogger();
        var handler = new CrashHandler(Writer(), logger, _time);
        logger.Handler = handler;

        handler.OnUnhandledException(new InvalidOperationException("first"), "test", isTerminating: false);
        _time.Advance(TimeSpan.FromSeconds(1));
        handler.OnUnhandledException(new InvalidOperationException("second"), "test", isTerminating: false);

        Assert.Equal(2, logger.Calls);
        Assert.Equal(2, Directory.GetFiles(LogDir, "crash-*.txt").Length);
    }

    [Fact]
    public void A_handler_without_a_logger_still_writes_reports()
    {
        var handler = new CrashHandler(Writer(), logger: null, _time);

        handler.OnUnhandledException(new InvalidOperationException("early"), "startup", isTerminating: true);

        Assert.Single(Directory.GetFiles(LogDir, "crash-*.txt"));
    }

    /// <summary>A logger that fails into the crash handler again (bounded, so a missing guard fails instead of overflowing).</summary>
    private sealed class ReenteringLogger : ILogger
    {
        private const int MaxDepth = 4;
        private int _depth;

        public CrashHandler? Handler { get; set; }

        public bool ReenterOnUiThread { get; init; }

        public int Calls { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Calls++;
            if (_depth >= MaxDepth)
            {
                return;
            }

            _depth++;
            try
            {
                var nested = new InvalidOperationException("failure while logging a failure");
                if (ReenterOnUiThread)
                {
                    Handler!.OnUiThreadException(nested);
                }
                else
                {
                    Handler!.OnUnhandledException(nested, "logger", isTerminating: true);
                }
            }
            finally
            {
                _depth--;
            }
        }
    }
}
