using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Controller.Runtime;

/// <summary>
/// The settings file behind the controller: load once, then debounced atomic saves. A read-only (newer) file is never
/// overwritten; the controller keeps working on its in-memory copy.
/// </summary>
public sealed class SettingsStoreAdapter : IControllerSettings, IDisposable
{
    private readonly SettingsStore store;
    private readonly ILogger logger;
    private bool readOnly;

    public SettingsStoreAdapter(SettingsStore store, ILogger<SettingsStoreAdapter>? logger = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.logger = logger ?? NullLogger<SettingsStoreAdapter>.Instance;
        store.SaveFailed += OnSaveFailed;
    }

    public AppSettings Load()
    {
        SettingsLoadResult result = store.Load();
        readOnly = result.IsReadOnly;
        if (result.Status != SettingsLoadStatus.Loaded)
        {
            logger.LogInformation("Settings loaded with status {Status}.", result.Status);
        }

        return result.Settings;
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (readOnly)
        {
            return;
        }

        store.ScheduleSave(settings);
    }

    /// <summary>Unsubscribes only: the settings store is a container singleton and the container disposes it.</summary>
    public void Dispose() => store.SaveFailed -= OnSaveFailed;

    private void OnSaveFailed(object? sender, SettingsSaveFailedEventArgs e) =>
        logger.LogWarning("Settings could not be saved ({Error}).", e.Error.GetType().Name);
}
