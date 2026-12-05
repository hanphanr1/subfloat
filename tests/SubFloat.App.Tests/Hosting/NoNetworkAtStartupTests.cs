using System.Diagnostics.Tracing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.Updates;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Hosting;

[CollectionDefinition(nameof(NetworkTelemetry), DisableParallelization = true)]
public sealed class NetworkTelemetry;

/// <summary>
/// AC20 (app part): starting and stopping the shell, the installer hook and the self-test open no connection and
/// resolve no host name. Uses the runtime's own networking telemetry, so any socket or HTTP use in the process shows up.
/// </summary>
[Collection(nameof(NetworkTelemetry))]
public sealed class NoNetworkAtStartupTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_listener_sees_a_connection_attempt_so_the_check_is_not_vacuous()
    {
        using var listener = new NetworkActivityListener();
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            // Port 9 (discard) on loopback: nothing listens, the attempt is refused at once.
            try
            {
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, 9), TestContext.Current.CancellationToken);
            }
            catch (SocketException)
            {
            }
        }

        Assert.NotEmpty(listener.Events);
    }

    [Fact]
    public async Task Shell_startup_and_shutdown_make_no_network_call()
    {
        var context = new AppLaunchContext(CommandLineOptions.Default, AppPaths.Resolve(_temp.Path, _temp.Combine("data")), "0.0.0-test");
        using var listener = new NetworkActivityListener();

        new VelopackStartupHook().Run([]);
        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        AppHost host = AppHost.Build(context, modules, s => s.AddHeadlessShellServices(context.Version));
        _ = host.Services.GetService(typeof(NavPageCatalog));
        await host.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await host.StopAsync(Bound));

        Assert.Empty(listener.Events);
    }

    [Fact]
    public void Self_test_makes_no_network_call()
    {
        using var output = new StringWriter();
        using var listener = new NetworkActivityListener();

        int code = SelfTest.Run(
            new AppLaunchContext(CommandLineOptions.Default with { Command = ShellCommand.SelfTest }, AppPaths.Resolve(_temp.Path, _temp.Combine("data")), "0.0.0-test"),
            [typeof(AppHost).Assembly],
            output);

        Assert.Equal(ShellExitCodes.Ok, code);
        Assert.Empty(listener.Events);
    }

    private sealed class NetworkActivityListener : EventListener
    {
        private static readonly string[] Sources = ["System.Net.Sockets", "System.Net.Http", "System.Net.NameResolution", "System.Net.Security"];
        private readonly Lock _gate = new();
        private readonly List<string> _events = [];

        public IReadOnlyList<string> Events
        {
            get
            {
                lock (_gate)
                {
                    return [.. _events];
                }
            }
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (Array.IndexOf(Sources, eventSource.Name) >= 0)
            {
                EnableEvents(eventSource, EventLevel.Informational);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            // Counter updates are periodic noise, not activity.
            if (eventData.EventName is null or "EventCounters")
            {
                return;
            }

            lock (_gate)
            {
                _events.Add($"{eventData.EventSource.Name}/{eventData.EventName}");
            }
        }
    }
}
