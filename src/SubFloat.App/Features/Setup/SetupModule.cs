using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.ModelManager;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.TranslationPreferences;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Setup;

/// <summary>
/// Registers the lazy Setup window coordinator and hosted service.
/// Registration only: zero WPF windows are instantiated until Setup is opened on first run or from the tray/Models page.
/// </summary>
internal sealed class SetupModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.TryAddSingleton<IModelTransferService>(sp => new RuntimeModelTransferService(
            sp.GetRequiredService<ModelStore>(),
            sp.GetRequiredService<IModelInventory>()));
        services.TryAddSingleton<IModelLinkOpener, ShellModelLinkOpener>();

        services.AddSingleton(sp =>
        {
            SetupCoordinator? coordinator = null;
            coordinator = new SetupCoordinator(
                sp.GetRequiredService<IUiDispatcher>(),
                () =>
                {
                    AppController appController = sp.GetRequiredService<AppController>();
                    IMainWindowService? mainWindow = sp.GetService<IMainWindowService>();
                    ILogger? logger = sp.GetService<ILoggerFactory>()?.CreateLogger("SubFloat.Setup");
                    IShellController shell = sp.GetRequiredService<IShellController>();
                    var viewModel = new SetupViewModel(
                        sp.GetRequiredService<ModelCatalog>(),
                        sp.GetRequiredService<IModelTransferService>(),
                        shell,
                        sp.GetRequiredService<Localizer>(),
                        sp.GetRequiredService<IModelLinkOpener>(),
                        sp.GetRequiredService<IUiDispatcher>(),
                        sp.GetRequiredService<TimeProvider>(),
                        requestClose: () => coordinator?.Close(),
                        openMainWindow: mainWindow is not null ? () => mainWindow.Show("overview") : null,
                        handoffBackgroundDownload: () =>
                        {
                            if (coordinator is null || coordinator.IsShuttingDown)
                            {
                                return;
                            }

                            _ = RunObservedBackgroundHandoffAsync(appController, logger);
                        },
                        hardware: HardwareProfile.Detect(shell.CurrentSettings.Compute),
                        secrets: sp.GetService<ISecretStore>(),
                        connectionTester: sp.GetService<ITranslationConnectionTester>());
                    return new WpfSetupWindowHost(new SetupWindow(viewModel));
                });
            return coordinator;
        });

        services.AddSingleton<ISetupWindowService>(sp => sp.GetRequiredService<SetupCoordinator>());
        services.AddSingleton<IHostedService>(sp => new SetupHostedService(
            sp.GetRequiredService<IShellController>(),
            sp.GetRequiredService<ITrayNavigationService>(),
            sp.GetRequiredService<SetupCoordinator>(),
            context,
            isInteractive: static () => Application.Current is not null,
            sp.GetService<IAppShutdownHook>()));
    }

    internal static async Task RunObservedBackgroundHandoffAsync(AppController controller, ILogger? logger)
    {
        try
        {
            // Setup closed before the translation pack finished: captions start on the speech model now, and the
            // controller adds translation once the pack is installed.
            await controller.StartAsync().ConfigureAwait(false);
            await controller.DownloadModelsAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // App is shutting down or download was cancelled; do not surface as an unobserved task exception.
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Background model download handoff failed after closing Setup.");
        }
    }
}
