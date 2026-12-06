using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Hosting;

/// <summary>
/// The app's service container and hosted-service lifecycle. Built from an empty host (no configuration files, no
/// environment variables, no console or event-log logging, no file watchers), so startup reads nothing it does not
/// need and opens no connection (AC20).
/// </summary>
/// <remarks>
/// <see cref="StopAsync"/> stops hosted services and then disposes the container, which disposes every service it
/// created (the caption pipeline included) through <see cref="IAsyncDisposable"/> where available. Both steps share one
/// time budget, so a hung service cannot keep the process alive.
/// </remarks>
public sealed class AppHost : IAsyncDisposable
{
    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly IHost _host;
    private readonly Lock _gate = new();
    private Task<bool>? _stop;

    private AppHost(IHost host, AppLaunchContext context)
    {
        _host = host;
        Context = context;
    }

    public AppLaunchContext Context { get; }

    public IServiceProvider Services => _host.Services;

    /// <param name="context">Options and folders for this launch.</param>
    /// <param name="modules">Feature modules, usually from <see cref="FeatureModuleDiscovery"/>.</param>
    /// <param name="configure">Extra registrations from the shell (applied after the modules, so they can override).</param>
    /// <param name="loggerProvider">Log sink. The caller keeps ownership: it outlives the host to log shutdown.</param>
    /// <exception cref="AggregateException">A registration cannot be constructed (validated while building).</exception>
    public static AppHost Build(
        AppLaunchContext context,
        IReadOnlyList<IFeatureModule> modules,
        Action<IServiceCollection>? configure = null,
        ILoggerProvider? loggerProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(modules);

        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = "SubFloat",
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(RedactingLoggerProvider.AppMinimumLevel);
        if (loggerProvider is not null)
        {
            builder.Logging.AddProvider(loggerProvider);
        }

        IServiceCollection services = builder.Services;
        services.AddSingleton<IHostLifetime, ShellHostLifetime>();
        services.AddSingleton(context);
        services.AddSingleton(context.Options);
        services.AddSingleton(context.Paths);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Localizer>();
        services.AddSingleton<NavPageCatalog>();

        foreach (IFeatureModule module in modules)
        {
            module.ConfigureServices(services, context);
        }

        configure?.Invoke(services);

        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        }));

        return new AppHost(builder.Build(), context);
    }

    /// <summary>Starts hosted services on the caller's context (the UI thread in the app).</summary>
    public Task StartAsync(CancellationToken cancellationToken = default) => _host.StartAsync(cancellationToken);

    /// <summary>Stops hosted services, then disposes the container. Safe to call more than once.</summary>
    /// <returns><c>true</c> when everything stopped and was disposed cleanly within <paramref name="timeout"/>.</returns>
    public Task<bool> StopAsync(TimeSpan timeout)
    {
        lock (_gate)
        {
            // On the thread pool: nothing below may depend on the caller's (UI) context, which may already be gone.
            return _stop ??= Task.Run(() => StopCoreAsync(timeout));
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(DefaultShutdownTimeout).ConfigureAwait(false);

    private async Task<bool> StopCoreAsync(TimeSpan timeout)
    {
        using var budget = new CancellationTokenSource(timeout);
        bool clean = true;
        ILogger? log = TryGetLogger();

        try
        {
            await _host.StopAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            clean = false;
            log?.LogWarning(ex, "A service failed to stop cleanly.");
        }

        // On the thread pool even when asynchronous: the container calls a plain IDisposable.Dispose inline, so a
        // blocking one would otherwise hold this method before the time budget is applied.
        Task dispose = _host is IAsyncDisposable asyncHost
            ? Task.Run(() => asyncHost.DisposeAsync().AsTask())
            : Task.Run(_host.Dispose);
        try
        {
            await dispose.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Nobody awaits a disposal that finishes late; observe its failure so it is not reported as unobserved.
            _ = dispose.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            clean = false;
            log?.LogWarning("Shutdown did not finish within {TimeoutMs} ms; exiting anyway.", (int)timeout.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            clean = false;
            log?.LogWarning(ex, "A service failed to dispose cleanly.");
        }

        return clean;
    }

    private ILogger? TryGetLogger()
    {
        try
        {
            return _host.Services.GetService<ILoggerFactory>()?.CreateLogger("SubFloat.Shutdown");
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>The UI owns the process lifetime; the host does not listen for console signals.</summary>
    private sealed class ShellHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
