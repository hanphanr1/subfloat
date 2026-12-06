using SubFloat.App.Features.Controller;
using SubFloat.Core.Catalog;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Selects the best already-installed ASR model for <c>--demo</c> so demo launches run real on-device ASR against
/// whichever Whisper model is cached (for example <c>whisper-tiny</c> in CI or <c>whisper-small-q5_1</c> locally).
/// </summary>
public static class DemoModelSelector
{
    private static readonly string[] PreferredOrder =
    [
        "whisper-small-q5_1",
        "whisper-base",
        "whisper-tiny",
        "whisper-small-q8_0",
        "whisper-small",
    ];

    public static string? SelectBestInstalledAsrModel(
        ModelCatalog catalog,
        string? configuredModelId,
        Func<string, ModelReadiness> getReadiness)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(getReadiness);

        if (!string.IsNullOrWhiteSpace(configuredModelId)
            && catalog.FindById(configuredModelId) is { Role: ModelRole.Asr }
            && getReadiness(configuredModelId) == ModelReadiness.Ready)
        {
            return configuredModelId;
        }

        foreach (string id in PreferredOrder)
        {
            if (catalog.FindById(id) is { Role: ModelRole.Asr } && getReadiness(id) == ModelReadiness.Ready)
            {
                return id;
            }
        }

        foreach (ModelCatalogEntry entry in catalog.GetByRole(ModelRole.Asr))
        {
            if (getReadiness(entry.Id) == ModelReadiness.Ready)
            {
                return entry.Id;
            }
        }

        return null;
    }
}
