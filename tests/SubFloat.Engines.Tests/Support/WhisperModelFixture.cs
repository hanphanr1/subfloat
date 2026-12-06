using System.Collections.Concurrent;
using System.Globalization;
using SubFloat.Core.Catalog;
using Xunit;

namespace SubFloat.Engines.Tests.Support;

/// <summary>
/// Ensures Whisper models required by engine integration tests are downloaded and SHA-256 verified
/// via Core's <see cref="ModelDownloader"/> into the shared <c>SUBFLOAT_MODEL_DIR</c> cache
/// (never inside the repository tree).
/// </summary>
public sealed class WhisperModelFixture
{
    public const string TinyModelId = "whisper-tiny";
    public const string BaseModelId = "whisper-base";

    /// <summary>
    /// Bounded overall timeout for a cold model download and SHA-256 verification.
    /// Decoupled from per-test load/decode timeouts so a slow cold download does not
    /// exhaust a short load/decode budget while still preventing infinite waits.
    /// </summary>
    public static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromMinutes(3);

    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> VerifiedModelPaths =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ModelCatalog Catalog = ModelCatalog.LoadDefault();

    public string CacheDirectory => ResolveSharedCacheDirectory();

    public Task<string> EnsureTinyModelAsync(CancellationToken cancellationToken = default)
        => EnsureModelAsync(TinyModelId, cancellationToken);

    public Task<string> EnsureBaseModelAsync(CancellationToken cancellationToken = default)
        => EnsureModelAsync(BaseModelId, cancellationToken);

    public async Task<string> EnsureModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        cancellationToken.ThrowIfCancellationRequested();

        Lazy<Task<string>> lazy = VerifiedModelPaths.GetOrAdd(
            modelId,
            static id => new Lazy<Task<string>>(() => DownloadOrVerifyAsync(id), LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested || lazy.Value.IsFaulted || lazy.Value.IsCanceled)
        {
            VerifiedModelPaths.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(modelId, lazy));
            throw;
        }
    }

    public static string ResolveSharedCacheDirectory()
    {
        string fallback = Path.Combine(Path.GetTempPath(), "subfloat-shared-models");
        string resolved = ModelStore.ResolveRootDirectory(fallback);
        EnsureOutsideRepositoryTree(resolved);
        return resolved;
    }

    private static async Task<string> DownloadOrVerifyAsync(string modelId)
    {
        string cacheRoot = ResolveSharedCacheDirectory();
        ModelCatalogEntry entry = Catalog.GetRequired(modelId);
        var store = new ModelStore(cacheRoot);

        using var downloadCts = new CancellationTokenSource(DefaultDownloadTimeout);
        try
        {
            // Fast path: if already installed with exact size, verify SHA-256 once without touching the network.
            ModelInstallInfo info = store.GetInstallInfo(entry);
            if (info.State == ModelInstallState.Installed)
            {
                ModelInstallInfo verified = await store.VerifyAsync(entry, downloadCts.Token).ConfigureAwait(false);
                if (verified.State == ModelInstallState.Verified)
                {
                    return verified.ModelPath;
                }
            }

            // Otherwise download and verify through Core's ModelDownloader into the shared cache.
            using var downloader = new ModelDownloader(store);
            string path = await downloader.DownloadAsync(entry, progress: null, downloadCts.Token).ConfigureAwait(false);
            EnsureOutsideRepositoryTree(path);
            return path;
        }
        catch (OperationCanceledException ex) when (downloadCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Timed out after {DefaultDownloadTimeout.TotalSeconds:F0} s while ensuring Whisper model '{modelId}'."),
                ex);
        }
    }

    private static void EnsureOutsideRepositoryTree(string targetPath)
    {
        string fullTarget = Path.GetFullPath(targetPath);
        string? repoRoot = TryFindRepositoryRoot(AppContext.BaseDirectory);
        if (repoRoot is null)
        {
            return;
        }

        string rootWithSep = repoRoot.EndsWith(Path.DirectorySeparatorChar)
            ? repoRoot
            : repoRoot + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (fullTarget.Equals(repoRoot, comparison) || fullTarget.StartsWith(rootWithSep, comparison))
        {
            throw new InvalidOperationException(
                "Model cache directory must reside outside the repository tree. Set SUBFLOAT_MODEL_DIR to a shared external cache.");
        }
    }

    private static string? TryFindRepositoryRoot(string startDirectory)
    {
        string? current = Path.GetFullPath(startDirectory);
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "SubFloat.slnx"))
                || Directory.Exists(Path.Combine(current, ".git"))
                || File.Exists(Path.Combine(current, ".git")))
            {
                return current;
            }

            current = Directory.GetParent(current)?.FullName;
        }

        return null;
    }
}

/// <summary>
/// Serialises Whisper model integration test classes so native CPU inference does not contend across
/// parallel test collections and timing measurements remain repeatable.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WhisperModelCollection : ICollectionFixture<WhisperModelFixture>
{
    public const string Name = "WhisperModels";
}
