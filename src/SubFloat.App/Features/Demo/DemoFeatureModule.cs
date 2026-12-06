using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Engines.Compute;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Feature module for <c>--demo</c> mode (PLAN LC-40).
/// Strictly zero overhead when <c>--demo</c> is NOT passed: registers no services, no hosted services, no windows,
/// and no timers. Discovered by <see cref="FeatureModuleDiscovery"/> in alphabetical order after
/// <see cref="ControllerModule"/> so its replacements cleanly override the default hardware audio source factory.
/// Real on-device ASR stays the default; scripted fallback wrappers are registered ONLY when
/// <see cref="DemoOptions.AllowScriptedFallback"/> is explicitly enabled.
/// </summary>
public sealed class DemoFeatureModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        if (!context.Options.Demo)
        {
            return;
        }

        DemoOptions demoOptions = DemoOptions.FromLaunch(context.Options);
        string resolvedWav = DemoSourceResolver.Resolve(demoOptions.SourcePath);

        services.AddSingleton(demoOptions);
        services.Replace(ServiceDescriptor.Singleton<IAudioSourceFactory>(sp =>
            new DemoAudioSourceFactory(resolvedWav, sp.GetRequiredService<TimeProvider>())));

        if (demoOptions.AllowScriptedFallback)
        {
            services.Replace(ServiceDescriptor.Singleton<IModelInventory>(sp =>
            {
                var realInventory = new CatalogModelInventory(
                    sp.GetRequiredService<ModelStore>(),
                    sp.GetRequiredService<ModelCatalog>());
                return new DemoModelInventory(realInventory, sp.GetRequiredService<ModelCatalog>(), allowScriptedFallback: true);
            }));

            services.Replace(ServiceDescriptor.Singleton<ITranscriberFactory>(sp =>
            {
                var realFactory = new WhisperTranscriberFactory(
                    sp.GetRequiredService<ModelStore>(),
                    sp.GetRequiredService<ModelCatalog>(),
                    new ComputeSelector(timeProvider: sp.GetRequiredService<TimeProvider>()));
                var demoInventory = (DemoModelInventory)sp.GetRequiredService<IModelInventory>();
                return new DemoTranscriberFactory(realFactory, demoInventory);
            }));
        }

        if (context.Options.Command == ShellCommand.Run)
        {
            services.AddSingleton<IHostedService>(sp => new DemoHostedService(
                sp.GetRequiredService<AppController>(),
                sp.GetRequiredService<ModelCatalog>(),
                sp.GetRequiredService<IModelInventory>(),
                sp.GetRequiredService<IAppShell>(),
                sp.GetRequiredService<IHostApplicationLifetime>(),
                sp.GetRequiredService<DemoOptions>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<ILogger<DemoHostedService>>()));
        }
    }
}
