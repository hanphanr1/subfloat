using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>The real module registers the controller without loading, opening or probing anything.</summary>
public sealed class ControllerModuleTests : IDisposable
{
    private readonly TestTempDirectory temp = new();

    public void Dispose() => temp.Dispose();

    [Fact]
    public async Task The_controller_resolves_from_the_app_host_idle_and_cheap()
    {
        var context = new AppLaunchContext(CommandLineOptions.Default, AppPaths.Resolve(temp.Path, temp.Combine("data")), "0.0.0-test");
        AppHost host = AppHost.Build(context, FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly), s => s.AddHeadlessShellServices(context.Version));

        var controller = (AppController)host.Services.GetService(typeof(AppController))!;
        var copy = (LocalizedAppState)host.Services.GetService(typeof(LocalizedAppState))!;
        var transcriberFactory = Assert.IsType<WhisperTranscriberFactory>(host.Services.GetService(typeof(ITranscriberFactory)));
        Assert.False(transcriberFactory.IsComputeSelectorCreated);
        Assert.Equal(0, controller.State.Version);
        Assert.Null(controller.Presenter);
        Assert.Equal("Phụ đề đang tắt", copy.Text.Status);

        await controller.InitializeAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        Assert.Contains(controller.State.Status, new[] { AppStatus.Off, AppStatus.SetupRequired });
        Assert.False(transcriberFactory.IsComputeSelectorCreated);

        Assert.True(await host.StopAsync(ControllerRig.Bound));
    }
}
