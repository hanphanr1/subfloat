using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SubFloat.App.Hosting;
using SubFloat.Core.Settings;

namespace SubFloat.App.Infrastructure.Secrets;

/// <summary>
/// Registers the DPAPI-backed <see cref="ISecretStore"/> at <see cref="AppPaths.SecretsFile"/>. Registration only: the
/// file is opened on first use, so startup does no secret I/O. The controller's translator factory and the Translation
/// page resolve this store.
/// </summary>
internal sealed class SecretsModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        string secretsFile = context.Paths.SecretsFile;
        services.TryAddSingleton<ISecretStore>(_ => new FileSecretStore(secretsFile, new DpapiSecretProtector()));
    }
}
