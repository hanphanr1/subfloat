using Microsoft.Extensions.Logging;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Local;
using SubFloat.Engines.Translation.Remote;

namespace SubFloat.App.Features.Controller.Runtime;

/// <summary>
/// The on-device Opus-MT translator (packs from the model store, preloaded when the spoken language is known) and the
/// optional OpenAI-compatible API translator (only reached when the settings carry an endpoint and consent; its key is
/// read from the secret store when one is registered).
/// </summary>
public sealed class EngineTranslatorFactory(
    ModelStore store, ISecretStore? secrets = null, TimeProvider? time = null, HardwareProfile? hardware = null,
    ILogger<EngineTranslatorFactory>? logger = null) : ITranslatorFactory
{
    private readonly ModelStore store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<LoadedTranslator> LoadAsync(
        TranslatorKind kind, AppSettings settings, string? sourceLanguage, CancellationToken cancellationToken) =>
        LoadAsync(kind, settings, sourceLanguage, onMiniMaxRegionResolved: null, cancellationToken);

    public async Task<LoadedTranslator> LoadAsync(
        TranslatorKind kind,
        AppSettings settings,
        string? sourceLanguage,
        Action<MiniMaxRegion>? onMiniMaxRegionResolved,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        bool preferStandard = OfflineTranslationModelAdvisor.SelectEnglishToVietnamese(
            settings.Translation.OfflineTier, (hardware ?? HardwareProfile.Detect(settings.Compute)).TotalMemoryBytes)
            == OfflineTranslationModelAdvisor.StandardPack;
        if (kind == TranslatorKind.Remote)
        {
            TranslationEndpoint endpoint = settings.Translation.Endpoint;
            bool hasLocalFallback = TranslationPacks.HasAnyInstalledPack(store.RootDirectory);
            OpenAiCompatibleTranslator remote;
            try
            {
                OpenAiCompatibleTranslatorOptions options = OpenAiCompatibleTranslatorOptions.FromEndpoint(
                    endpoint,
                    secretName: SecretNames.ForTranslationEndpoint(endpoint),
                    maxRetries: hasLocalFallback ? 0 : OpenAiCompatibleTranslatorOptions.DefaultMaxRetries,
                    onRegionResolved: onMiniMaxRegionResolved);
                remote = new OpenAiCompatibleTranslator(options, secrets, time);
            }
            catch (Exception ex) when (ex is ArgumentException or RemoteTranslationException)
            {
                throw new ControllerIssueException(AppIssueCode.EndpointUnreachable, "The endpoint settings are not usable.", ex);
            }

            if (hasLocalFallback)
            {
                // Lazy fallback: OpusMtTranslator loads zero weights until a remote failure or >1.8 s TTFT triggers fallback,
                // and unloads automatically after consecutive primary successes so RAM returns to baseline.
                var localFallback = new OpusMtTranslator(new OpusMtTranslatorOptions(store.RootDirectory, preferEnhancedPacks: preferStandard));
                var wrapped = new FallbackTranslator(
                    remote,
                    localFallback,
                    primaryTimeout: FallbackTranslator.DefaultPrimaryTimeout,
                    timeProvider: time,
                    ownsTranslators: true,
                    unloadFallbackAsync: ct => localFallback.UnloadAsync(ct));
                return new LoadedTranslator(wrapped, () => wrapped.DisposeAsync());
            }

            return new LoadedTranslator(remote, () =>
            {
                remote.Dispose();
                return ValueTask.CompletedTask;
            });
        }

        var local = new OpusMtTranslator(new OpusMtTranslatorOptions(
            store.RootDirectory, preferEnhancedPacks: preferStandard, log: entry =>
            {
                if (entry.EventName == "load.fallback")
                {
                    logger?.LogWarning("Offline Standard could not load. Trying Offline Light.");
                }
            }));
        try
        {
            if (sourceLanguage is not null)
            {
                await local.LoadAsync(sourceLanguage, settings.Languages.Target, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            await local.DisposeAsync().ConfigureAwait(false);
            if (ex is OpusMtException { Kind: OpusMtErrorKind.PackMissing })
            {
                throw new ControllerIssueException(AppIssueCode.TranslationModelMissing, "A translation pack is missing.", ex);
            }

            if (ex is OpusMtException)
            {
                throw new ControllerIssueException(AppIssueCode.TranslationFailed, "The translator could not load.", ex);
            }

            throw;
        }

        return new LoadedTranslator(local, () => local.DisposeAsync());
    }
}
