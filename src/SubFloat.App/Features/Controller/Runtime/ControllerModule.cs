using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Engines.Memory;

namespace SubFloat.App.Features.Controller.Runtime;

/// <summary>
/// Registers <see cref="AppController"/> and its real engines. Registration only: nothing is loaded, opened or
/// probed until a command runs (SPEC §4.9, AC20). The controller owns the settings file: other features change
/// settings through <see cref="AppController.UpdateSettingsAsync"/>.
/// </summary>
internal sealed class ControllerModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.AddSingleton(_ => ModelCatalog.LoadDefault());
        services.AddSingleton(_ => ModelStore.FromPaths(context.Paths));
        services.AddSingleton(sp => new SettingsStore(context.Paths.SettingsFile, timeProvider: sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IControllerSettings>(sp => new SettingsStoreAdapter(
            sp.GetRequiredService<SettingsStore>(), sp.GetService<ILogger<SettingsStoreAdapter>>()));
        services.AddSingleton<IModelInventory>(sp => new CatalogModelInventory(
            sp.GetRequiredService<ModelStore>(), sp.GetRequiredService<ModelCatalog>()));
        services.AddSingleton<ITranscriberFactory>(sp => new WhisperTranscriberFactory(
            sp.GetRequiredService<ModelStore>(), sp.GetRequiredService<ModelCatalog>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ITranslatorFactory>(sp => new EngineTranslatorFactory(
            sp.GetRequiredService<ModelStore>(), sp.GetService<ISecretStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IAudioSourceFactory>(sp => new WindowsAudioSourceFactory(
            sp.GetRequiredService<TimeProvider>(),
            context.Options.Demo ? context.Options.DemoSource ?? WindowsAudioSourceFactory.BuiltInDemoFile : null,
            context.Options.DumpAsrWav,
            sp.GetService<ILogger<WindowsAudioSourceFactory>>()));
        services.AddSingleton<ICaptionPipelineFactory>(sp => new CaptionPipelineFactory(
            sp.GetRequiredService<TimeProvider>(), context.Paths.HistoryDirectory));
        services.AddSingleton(sp => new AppController(
            sp.GetRequiredService<IControllerSettings>(),
            sp.GetRequiredService<IModelInventory>(),
            sp.GetRequiredService<ModelCatalog>(),
            sp.GetRequiredService<ITranscriberFactory>(),
            sp.GetRequiredService<ITranslatorFactory>(),
            sp.GetRequiredService<IAudioSourceFactory>(),
            sp.GetRequiredService<ICaptionPipelineFactory>(),
            sp.GetService<ILogger<AppController>>(),
            sp.GetRequiredService<TimeProvider>(),
            idle =>
            {
                if (idle)
                {
                    NativeHeap.ReleaseAfterUnload();
                }
                else
                {
                    NativeHeap.Trim();
                }
            },
            HardwareProfile.Detect(null)));
        services.AddSingleton(sp => new LocalizedAppState(
            sp.GetRequiredService<Core.Localization.Localizer>(), sp.GetRequiredService<AppController>()));
    }
}
