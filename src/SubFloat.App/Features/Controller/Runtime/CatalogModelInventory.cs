using SubFloat.Core.Catalog;

namespace SubFloat.App.Features.Controller.Runtime;

/// <summary>
/// Model files in the <see cref="ModelStore"/>: readiness from file sizes (no hashing), downloads through the verified
/// <see cref="ModelDownloader"/>. The downloader (and its HTTP client) is created on the first download only, so
/// starting the app opens no connection (AC20); it is kept for later downloads and released on dispose.
/// </summary>
public sealed class CatalogModelInventory(ModelStore store, ModelCatalog catalog) : IModelInventory, IDisposable
{
    private readonly ModelStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ModelCatalog catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly Lock gate = new();
    private ModelDownloader? downloader;
    private bool disposed;

    public ModelReadiness GetReadiness(string modelId)
    {
        if (catalog.FindById(modelId) is not { } entry)
        {
            return ModelReadiness.Unavailable;
        }

        return store.GetInstallInfo(entry).State switch
        {
            ModelInstallState.Installed or ModelInstallState.Verified => ModelReadiness.Ready,
            ModelInstallState.Partial => ModelReadiness.Partial,
            ModelInstallState.Corrupt => ModelReadiness.Corrupt,
            ModelInstallState.NotPublished => ModelReadiness.Unavailable,
            _ => ModelReadiness.Missing,
        };
    }

    public async Task DownloadAsync(string modelId, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken)
    {
        ModelCatalogEntry entry = catalog.FindById(modelId)
            ?? throw new ModelDownloadException(ModelDownloadErrorKind.NotPublished, modelId, "The model is not in the catalog.");
        ModelDownloader current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            current = downloader ??= new ModelDownloader(store);
        }

        await current.DownloadAsync(entry, progress, cancellationToken).ConfigureAwait(false);
    }

    public void Delete(string modelId)
    {
        if (catalog.FindById(modelId) is { } entry)
        {
            store.Delete(entry);
        }
    }

    public void Dispose()
    {
        ModelDownloader? owned;
        lock (gate)
        {
            disposed = true;
            owned = downloader;
            downloader = null;
        }

        owned?.Dispose();
    }
}
