using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SubFloat.App.Infrastructure.Crash;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.App.Infrastructure.SingleInstance;

namespace SubFloat.App.Hosting;

/// <summary>
/// Runs the primary instance: logging and crash handling first, then the service container from every feature module,
/// then the WPF message loop. When the loop ends, hosted services are stopped and the container (caption pipeline
/// included) is disposed within <see cref="AppHost.DefaultShutdownTimeout"/>, off the UI thread, so a hung service
/// cannot keep the process alive.
/// </summary>
public static class AppRunner
{
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(1);

    public static int Run(AppLaunchContext context, IInstanceGate gate)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(gate);

        TimeProvider time = TimeProvider.System;
        var redactor = new LogRedactor();
        var privacy = new LogPrivacy();
        using var loggerProvider = new RedactingLoggerProvider(
            new RollingFileLogSink(context.Paths.LogsDirectory), privacy, redactor, LogLevel.Information, time);
        ILogger log = loggerProvider.CreateLogger("SubFloat.Shell");
        var crash = new CrashHandler(new CrashReportWriter(context.Paths.LogsDirectory, context.Version, redactor, time), log, time);
        using IDisposable crashHooks = crash.Install();

        var app = new App(crash, log);
        app.InitializeComponent();

        AppHost host;
        try
        {
            host = AppHost.Build(
                context,
                FeatureModuleDiscovery.Discover(typeof(App).Assembly),
                services =>
                {
                    services.AddSingleton(redactor);
                    services.AddSingleton(privacy);
                    services.AddSingleton(crash);
                    services.AddSingleton<IAppShell>(app);
                    services.AddSingleton<ISystemAnimationSource, WpfSystemAnimationSource>();
                    services.AddSingleton(sp => new ReducedMotionService(sp.GetRequiredService<ISystemAnimationSource>()));
                },
                loggerProvider);
        }
        catch (Exception ex)
        {
            crash.OnUnhandledException(ex, "AppHost.Build", isTerminating: true);
            return ShellExitCodes.Failure;
        }

        app.Attach(host, gate);
        try
        {
            return app.Run();
        }
        finally
        {
            app.Detach(gate);
            bool clean = Stop(host);
            log.LogInformation("Shutdown finished: {Outcome}.", clean ? "clean" : "timed out or a service failed");
        }
    }

    private static bool Stop(AppHost host)
    {
        try
        {
            Task<bool> stop = Task.Run(() => host.StopAsync(AppHost.DefaultShutdownTimeout));
            return stop.Wait(AppHost.DefaultShutdownTimeout + ShutdownGrace) && stop.Result;
        }
        catch (AggregateException)
        {
            return false;
        }
    }
}
