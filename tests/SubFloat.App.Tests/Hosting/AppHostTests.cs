using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Hosting;

public sealed class AppHostTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private AppLaunchContext Context() => new(
        CommandLineOptions.Default,
        AppPaths.Resolve(_temp.Path, _temp.Combine("data")),
        "0.0.0-test");

    [Fact]
    public async Task Module_services_and_shell_services_are_registered()
    {
        await using AppHost host = AppHost.Build(Context(), [new DiscoverableTestModule()]);

        Assert.NotNull(host.Services.GetRequiredService<TestPipeline>());
        Assert.NotNull(host.Services.GetRequiredService<Localizer>());
        Assert.NotNull(host.Services.GetRequiredService<AppPaths>());
        Assert.Same(host.Context, host.Services.GetRequiredService<AppLaunchContext>());
        NavPageCatalog catalog = host.Services.GetRequiredService<NavPageCatalog>();
        Assert.Equal(["test-page"], catalog.Pages.Select(p => p.Id));
    }

    [Fact]
    public async Task Stopping_disposes_the_pipeline_and_other_container_services()
    {
        AppHost host = AppHost.Build(Context(), [new DiscoverableTestModule()]);
        TestPipeline pipeline = host.Services.GetRequiredService<TestPipeline>();
        await host.StartAsync(TestContext.Current.CancellationToken);

        bool clean = await host.StopAsync(Bound);

        Assert.True(clean);
        Assert.True(pipeline.Disposed);
    }

    [Fact]
    public async Task Hosted_services_start_and_stop_with_the_host()
    {
        var service = new RecordingHostedService();
        AppHost host = AppHost.Build(Context(), [], s => s.AddSingleton<IHostedService>(service));

        await host.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(service.Started);

        Assert.True(await host.StopAsync(Bound));
        Assert.True(service.Stopped);
    }

    [Fact]
    public async Task A_service_that_hangs_on_dispose_cannot_block_shutdown_past_the_timeout()
    {
        var gate = new TaskCompletionSource();
        AppHost host = AppHost.Build(Context(), [], s => s.AddSingleton(_ => new HangingDisposable(gate.Task)));
        _ = host.Services.GetRequiredService<HangingDisposable>();
        await host.StartAsync(TestContext.Current.CancellationToken);

        Task<bool> stop = host.StopAsync(TimeSpan.FromMilliseconds(200));
        Task first = await Task.WhenAny(stop, Task.Delay(Bound, TestContext.Current.CancellationToken));

        Assert.Same(stop, first);
        Assert.False(await stop);
        gate.SetResult();
    }

    [Fact]
    public async Task A_service_that_blocks_in_a_synchronous_dispose_cannot_block_shutdown_past_the_timeout()
    {
        var blocker = new SyncBlockingDisposable(failWhenReleased: false);
        AppHost host = AppHost.Build(Context(), [], s => s.AddSingleton(_ => blocker));
        _ = host.Services.GetRequiredService<SyncBlockingDisposable>();
        await host.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            // The blocking Dispose runs inside StopAsync's own call chain, so the bounded wait guards against a hang.
            Task<bool> stop = Task.Run(() => host.StopAsync(TimeSpan.FromMilliseconds(200)), TestContext.Current.CancellationToken);
            Task first = await Task.WhenAny(stop, Task.Delay(Bound, TestContext.Current.CancellationToken));

            Assert.Same(stop, first);
            Assert.False(await stop);
            Assert.True(blocker.Entered.IsSet);
        }
        finally
        {
            blocker.Release();
        }
    }

    [Fact]
    public async Task A_dispose_that_fails_after_the_timeout_is_not_left_unobserved()
    {
        string marker = "late dispose failure " + Guid.NewGuid().ToString("N");
        int unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.Flatten().InnerExceptions.Any(x => x.Message == marker))
            {
                Interlocked.Increment(ref unobserved);
            }
        }

        var blocker = new SyncBlockingDisposable(failWhenReleased: true, marker);
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await StopWithLateFailureAsync(blocker);
            blocker.Release();
            Assert.True(blocker.Exited.Wait(Bound, TestContext.Current.CancellationToken));

            // The disposal task faults just after Exited is set; give it time to finish, then let the finalizer run.
            for (int i = 0; i < 20 && Volatile.Read(ref unobserved) == 0; i++)
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally
        {
            blocker.Release();
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private async Task StopWithLateFailureAsync(SyncBlockingDisposable blocker)
    {
        AppHost host = AppHost.Build(Context(), [], s => s.AddSingleton(_ => blocker));
        _ = host.Services.GetRequiredService<SyncBlockingDisposable>();
        Task<bool> stop = Task.Run(() => host.StopAsync(TimeSpan.FromMilliseconds(100)), TestContext.Current.CancellationToken);
        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(Bound, TestContext.Current.CancellationToken)));
        Assert.False(await stop);
    }

    [Fact]
    public async Task A_throwing_hosted_service_stop_still_disposes_the_container()
    {
        AppHost host = AppHost.Build(Context(), [new DiscoverableTestModule()], s => s.AddSingleton<IHostedService, ThrowingOnStopService>());
        TestPipeline pipeline = host.Services.GetRequiredService<TestPipeline>();
        await host.StartAsync(TestContext.Current.CancellationToken);

        bool clean = await host.StopAsync(Bound);

        Assert.False(clean);
        Assert.True(pipeline.Disposed);
    }

    [Fact]
    public async Task Stop_twice_is_harmless()
    {
        AppHost host = AppHost.Build(Context(), [new DiscoverableTestModule()]);
        await host.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(await host.StopAsync(Bound));
        Assert.True(await host.StopAsync(Bound));
        await host.DisposeAsync();
    }

    [Fact]
    public void A_module_that_registers_a_service_with_a_missing_dependency_fails_at_build()
    {
        Assert.ThrowsAny<Exception>(() => AppHost.Build(Context(), [], s => s.AddSingleton<NeedsMissingDependency>()));
    }

    [Fact]
    public async Task Building_the_host_creates_no_folders()
    {
        AppLaunchContext context = Context();

        await using AppHost host = AppHost.Build(context, [new DiscoverableTestModule()]);

        Assert.False(Directory.Exists(context.Paths.SettingsDirectory));
    }

    /// <summary>
    /// LC-P0-1 (Bug #5): the app's default log (<see cref="RedactingLoggerProvider.CreateForApp"/>, as AppRunner builds
    /// it) behind the host writes SubFloat Information to <c>subfloat.log</c>, drops Debug, and omits transcripts.
    /// </summary>
    [Fact]
    public async Task The_default_app_log_writes_subfloat_information_to_subfloat_log()
    {
        string logs = _temp.Combine("logs");
        using (RedactingLoggerProvider provider = RedactingLoggerProvider.CreateForApp(logs, new LogPrivacy(), new LogRedactor(), TimeProvider.System))
        {
            await using AppHost host = AppHost.Build(Context(), [], loggerProvider: provider);
            ILogger<AppController> controller = host.Services.GetRequiredService<ILogger<AppController>>();
            ILogger overlay = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SubFloat.App.Features.Overlay.Captions.CaptionOverlayHost");

            controller.LogInformation("Captions paused.");
            overlay.LogInformation("Overlay shown.");
            controller.LogDebug("Debug detail that stays out of the file.");
            controller.LogInformation("Final {TranscriptText}", "Getting started is simple.");
        }

        string text = File.ReadAllText(System.IO.Path.Combine(logs, RollingFileLogSink.FileName));
        Assert.Contains(" INF SubFloat.App.Features.Controller.AppController: Captions paused.", text, StringComparison.Ordinal);
        Assert.Contains(" INF SubFloat.App.Features.Overlay.Captions.CaptionOverlayHost: Overlay shown.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Debug detail", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Getting started", text, StringComparison.Ordinal);
        Assert.Contains(LogPrivacy.TranscriptOmitted, text, StringComparison.Ordinal);
    }

    private sealed class RecordingHostedService : IHostedService
    {
        public bool Started { get; private set; }

        public bool Stopped { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stopped = true;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingOnStopService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("stop failed");
    }

    private sealed class HangingDisposable(Task gate) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await gate.ConfigureAwait(false);
    }

    /// <summary>A native wrapper whose synchronous <see cref="IDisposable.Dispose"/> blocks (e.g. a stuck audio device).</summary>
    private sealed class SyncBlockingDisposable(bool failWhenReleased, string message = "") : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Exited { get; } = new();

        public void Release() => _release.Set();

        public void Dispose()
        {
            Entered.Set();
            _release.Wait();
            Exited.Set();
            if (failWhenReleased)
            {
                throw new InvalidOperationException(message);
            }
        }
    }

    private sealed class NeedsMissingDependency(IComparable<Guid> missing)
    {
        public IComparable<Guid> Missing { get; } = missing;
    }
}
