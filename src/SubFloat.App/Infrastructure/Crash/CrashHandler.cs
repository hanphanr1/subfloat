using Microsoft.Extensions.Logging;

namespace SubFloat.App.Infrastructure.Crash;

/// <summary>
/// Last line of defence for exceptions nobody caught. Unhandled exceptions (any thread) get a crash report and a
/// critical log line; unobserved task exceptions are logged and marked observed; UI-thread exceptions get a report and
/// the app keeps running, unless they come in a burst (then the app is allowed to stop instead of looping on an error).
/// </summary>
public sealed class CrashHandler
{
    /// <summary>More than this many UI-thread exceptions within <see cref="UiBurstWindow"/> stop the app.</summary>
    public const int UiBurstLimit = 3;

    public static readonly TimeSpan UiBurstWindow = TimeSpan.FromSeconds(10);

    [ThreadStatic]
    private static bool s_handling;

    private readonly CrashReportWriter _writer;
    private readonly ILogger? _logger;
    private readonly TimeProvider _time;
    private readonly Queue<DateTimeOffset> _recentUiFailures = new(UiBurstLimit + 1);
    private readonly Lock _gate = new();

    public CrashHandler(CrashReportWriter writer, ILogger? logger, TimeProvider time)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger;
    }

    /// <summary>Subscribes to the process-wide exception events; dispose to unsubscribe.</summary>
    public IDisposable Install()
    {
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        return new Hooks(this);
    }

    /// <remarks>
    /// A failure raised on the same thread while one is being handled (by the logger, or a nested dispatcher frame) is
    /// skipped: the outer report stands, and handling cannot recurse.
    /// </remarks>
    public void OnUnhandledException(Exception exception, string source, bool isTerminating)
    {
        if (s_handling)
        {
            return;
        }

        s_handling = true;
        try
        {
            string? path = _writer.Write(exception, source, isTerminating);
            Log(LogLevel.Critical, exception, "Unhandled exception from {Source}; crash report written: {ReportWritten}.", source, path is not null);
        }
        finally
        {
            s_handling = false;
        }
    }

    public void OnUnobservedTaskException(AggregateException exception)
    {
        if (s_handling)
        {
            return;
        }

        s_handling = true;
        try
        {
            Log(LogLevel.Warning, exception, "A background task failed and nobody observed it.");
        }
        finally
        {
            s_handling = false;
        }
    }

    /// <returns><c>true</c> to mark the exception handled and keep running.</returns>
    public bool OnUiThreadException(Exception exception)
    {
        bool keepRunning;
        lock (_gate)
        {
            DateTimeOffset now = _time.GetUtcNow();
            while (_recentUiFailures.Count > 0 && now - _recentUiFailures.Peek() >= UiBurstWindow)
            {
                _recentUiFailures.Dequeue();
            }

            _recentUiFailures.Enqueue(now);
            keepRunning = _recentUiFailures.Count <= UiBurstLimit;
        }

        OnUnhandledException(exception, "Dispatcher.UnhandledException", isTerminating: !keepRunning);
        return keepRunning;
    }

    private void OnAppDomainUnhandled(object? sender, UnhandledExceptionEventArgs e)
    {
        Exception exception = e.ExceptionObject as Exception
            ?? new InvalidOperationException("A non-exception object was thrown: " + e.ExceptionObject?.GetType().FullName);
        OnUnhandledException(exception, "AppDomain.UnhandledException", e.IsTerminating);
    }

    private void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        OnUnobservedTaskException(e.Exception);
        e.SetObserved();
    }

    private void Log(LogLevel level, Exception exception, string message, params object?[] args)
    {
        try
        {
#pragma warning disable CA2254 // Templates are the constants above.
            _logger?.Log(level, exception, message, args);
#pragma warning restore CA2254
        }
        catch (Exception)
        {
            // Never let logging turn a handled failure into a second one.
        }
    }

    private sealed class Hooks(CrashHandler owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                AppDomain.CurrentDomain.UnhandledException -= owner.OnAppDomainUnhandled;
                TaskScheduler.UnobservedTaskException -= owner.OnUnobserved;
            }
        }
    }
}
