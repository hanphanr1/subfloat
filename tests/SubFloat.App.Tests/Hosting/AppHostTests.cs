using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Hosting;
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

    private sealed class NeedsMissingDependency(IComparable<Guid> missing)
    {
        public IComparable<Guid> Missing { get; } = missing;
    }
}
