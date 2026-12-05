using System.Buffers;
using System.Security.Cryptography;
using SubFloat.Core.Settings;

namespace SubFloat.Core.Catalog;

/// <summary>Installation state of a catalog model on disk.</summary>
public enum ModelInstallState
{
    /// <summary>Neither the verified model file nor a partial download exists.</summary>
    NotInstalled,

    /// <summary>Only a resumable <c>.part</c> file exists; never treated as installed.</summary>
    Partial,

    /// <summary>Final model file exists with the exact expected byte length (hash not yet re-read).</summary>
    Installed,

    /// <summary>Final model file exists and passed full streamed SHA-256 verification.</summary>
    Verified,

    /// <summary>Final model file exists but has the wrong byte length or failed SHA-256 verification.</summary>
    Corrupt,

    /// <summary>The catalog entry is marked unpublished and cannot be installed yet.</summary>
    NotPublished,
}

/// <summary>Snapshot of a model's on-disk paths and installation state.</summary>
public sealed record ModelInstallInfo(
    string ModelId,
    ModelInstallState State,
    string ModelPath,
    string PartialPath,
    long ExpectedBytes,
    long ExistingBytes,
    long PartialBytes)
{
    /// <summary><c>true</c> only when the final model file is installed or verified; a partial file is never installed.</summary>
    public bool IsInstalled => State is ModelInstallState.Installed or ModelInstallState.Verified;
}

/// <summary>
/// Manages safe on-disk model paths, <c>SUBFLOAT_MODEL_DIR</c> resolution, and streaming SHA-256 verification.
/// Every path derived from a catalog entry is validated and checked to remain strictly inside <see cref="RootDirectory"/>.
/// </summary>
public sealed class ModelStore
{
    /// <summary>Environment variable overriding the default models cache directory (SPEC §7).</summary>
    public const string ModelDirEnvironmentVariable = "SUBFLOAT_MODEL_DIR";

    /// <summary>File suffix reserved exclusively for in-progress resumable downloads.</summary>
    public const string PartialFileSuffix = ".part";

    /// <summary>Manifest file written last inside a published multi-file pack directory.</summary>
    public const string ManifestFileName = ".subfloat-manifest.json";

    /// <summary>Suffix used for per-model staging directories (<c>.&lt;id&gt;.staging</c>) under <see cref="RootDirectory"/>.</summary>
    public const string StagingDirectorySuffix = ".staging";

    /// <summary>Maximum allowed byte size of an installed pack manifest file (64 KiB).</summary>
    public const int MaxManifestBytes = 64 * 1024;

    private readonly string _rootWithSeparator;

    public ModelStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory.Trim());
        _rootWithSeparator = EnsureTrailingSeparator(RootDirectory);
    }

    public string RootDirectory { get; }

    /// <summary>
    /// Resolves the model store directory: prefers <c>SUBFLOAT_MODEL_DIR</c> when set and non-blank,
    /// otherwise falls back to <paramref name="defaultDirectory"/>.
    /// </summary>
    public static string ResolveRootDirectory(
        string? defaultDirectory = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        Func<string, string?> reader = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string? envDir = reader(ModelDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.GetFullPath(envDir.Trim());
        }

        if (!string.IsNullOrWhiteSpace(defaultDirectory))
        {
            return Path.GetFullPath(defaultDirectory.Trim());
        }

        throw new InvalidOperationException(
            $"Neither {ModelDirEnvironmentVariable} nor a default models directory was provided.");
    }

    /// <summary>Creates a <see cref="ModelStore"/> using <c>SUBFLOAT_MODEL_DIR</c> or <see cref="AppPaths.ModelsDirectory"/>.</summary>
    public static ModelStore FromPaths(AppPaths paths, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new ModelStore(ResolveRootDirectory(paths.ModelsDirectory, getEnvironmentVariable));
    }

    /// <summary>Returns the canonical per-model subdirectory inside <see cref="RootDirectory"/>.</summary>
    public string GetModelDirectory(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!ModelCatalogValidator.IsValidModelId(entry.Id))
        {
            throw new ModelCatalogValidationException([$"Unsafe model id '{entry.Id}'."]);
        }

        string candidate = Path.GetFullPath(Path.Combine(RootDirectory, entry.Id));
        EnsureContainedIn(candidate, _rootWithSeparator, entry.Id);
        return candidate;
    }

    /// <summary>Returns the canonical staging directory (<c>&lt;root&gt;/.&lt;id&gt;.staging</c>) for a multi-file pack.</summary>
    public string GetStagingDirectory(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!ModelCatalogValidator.IsValidModelId(entry.Id))
        {
            throw new ModelCatalogValidationException([$"Unsafe model id '{entry.Id}'."]);
        }

        string candidate = Path.GetFullPath(Path.Combine(RootDirectory, "." + entry.Id + StagingDirectorySuffix));
        EnsureContainedIn(candidate, _rootWithSeparator, entry.Id);
        return candidate;
    }

    /// <summary>Returns the canonical manifest path (<c>&lt;root&gt;/&lt;id&gt;/.subfloat-manifest.json</c>) for a multi-file pack.</summary>
    public string GetManifestPath(ModelCatalogEntry entry) => Path.Combine(GetModelDirectory(entry), ManifestFileName);

    /// <summary>Returns the canonical path for <paramref name="fileName"/> inside the model directory of <paramref name="entry"/>.</summary>
    public string GetPackFilePath(ModelCatalogEntry entry, string fileName)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!ModelCatalogValidator.IsValidFileName(fileName))
        {
            throw new ModelCatalogValidationException([$"Unsafe file name '{fileName}' for model '{entry.Id}'."]);
        }

        string modelDir = GetModelDirectory(entry);
        string candidate = Path.GetFullPath(Path.Combine(modelDir, fileName));
        EnsureContainedIn(candidate, EnsureTrailingSeparator(modelDir), entry.Id);
        return candidate;
    }

    /// <summary>Returns the canonical final model file path inside <see cref="RootDirectory"/>.</summary>
    public string GetModelPath(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!ModelCatalogValidator.IsValidFileName(entry.FileName))
        {
            throw new ModelCatalogValidationException([$"Unsafe file name '{entry.FileName}' for model '{entry.Id}'."]);
        }

        string modelDir = GetModelDirectory(entry);
        string candidate = Path.GetFullPath(Path.Combine(modelDir, entry.FileName));
        EnsureContainedIn(candidate, EnsureTrailingSeparator(modelDir), entry.Id);
        return candidate;
    }

    /// <summary>Returns the canonical resumable <c>.part</c> path for <paramref name="entry"/>.</summary>
    public string GetPartialPath(ModelCatalogEntry entry) => GetModelPath(entry) + PartialFileSuffix;

    /// <summary>
    /// Performs a fast filesystem metadata check without reading file contents.
    /// A <c>.part</c> file is never reported as installed; a final file with the wrong byte count is reported as <see cref="ModelInstallState.Corrupt"/>.
    /// </summary>
    public ModelInstallInfo GetInstallInfo(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string finalPath = GetModelPath(entry);
        string partPath = finalPath + PartialFileSuffix;

        long partialBytes = TryGetFileLength(partPath);
        long existingBytes = TryGetFileLength(finalPath);

        if (existingBytes >= 0)
        {
            ModelInstallState state = existingBytes == entry.Bytes
                ? ModelInstallState.Installed
                : ModelInstallState.Corrupt;
            return new ModelInstallInfo(
                entry.Id,
                state,
                finalPath,
                partPath,
                entry.Bytes,
                existingBytes,
                Math.Max(0L, partialBytes));
        }

        if (partialBytes >= 0)
        {
            return new ModelInstallInfo(
                entry.Id,
                ModelInstallState.Partial,
                finalPath,
                partPath,
                entry.Bytes,
                0L,
                partialBytes);
        }

        return new ModelInstallInfo(
            entry.Id,
            ModelInstallState.NotInstalled,
            finalPath,
            partPath,
            entry.Bytes,
            0L,
            0L);
    }

    /// <summary>
    /// Streams the installed model file through SHA-256 using a fixed 80 KiB pooled buffer (no whole-file buffering)
    /// and compares all 32 digest bytes in constant time.
    /// </summary>
    public async Task<ModelInstallInfo> VerifyAsync(ModelCatalogEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ModelCatalogValidator.ValidateEntryAndThrow(entry);

        ModelInstallInfo info = GetInstallInfo(entry);
        if (info.State != ModelInstallState.Installed)
        {
            return info;
        }

        byte[] expectedHash = Convert.FromHexString(entry.Sha256);
        bool matches = await VerifyFileHashAsync(
            info.ModelPath,
            entry.Bytes,
            expectedHash,
            onBytesHashed: null,
            cancellationToken).ConfigureAwait(false);

        return info with { State = matches ? ModelInstallState.Verified : ModelInstallState.Corrupt };
    }

    /// <summary>Deletes any installed or partial files for <paramref name="entry"/> and removes an empty model directory.</summary>
    public bool Delete(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string finalPath = GetModelPath(entry);
        string partPath = finalPath + PartialFileSuffix;
        string modelDir = Path.GetDirectoryName(finalPath)!;

        bool removedAny = false;
        if (TryDeleteFile(finalPath))
        {
            removedAny = true;
        }

        if (TryDeleteFile(partPath))
        {
            removedAny = true;
        }

        try
        {
            if (Directory.Exists(modelDir) && !Directory.EnumerateFileSystemEntries(modelDir).Any())
            {
                Directory.Delete(modelDir, recursive: false);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return removedAny;
    }

    /// <summary>
    /// Streams <paramref name="filePath"/> in fixed 80 KiB pooled chunks through SHA-256, verifies exact byte length,
    /// and compares the full 32-byte digest with <see cref="CryptographicOperations.FixedTimeEquals"/>.
    /// </summary>
    internal static async Task<bool> VerifyFileHashAsync(
        string filePath,
        long expectedBytes,
        ReadOnlyMemory<byte> expectedHashBytes,
        Action<long>? onBytesHashed,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ModelDownloader.CopyBufferSizeBytes);
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: ModelDownloader.CopyBufferSizeBytes,
                useAsync: true);

            if (stream.Length != expectedBytes)
            {
                return false;
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Memory<byte> slice = buffer.AsMemory(0, ModelDownloader.CopyBufferSizeBytes);
            long totalRead = 0;

            while (true)
            {
                int read = await stream.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > expectedBytes)
                {
                    return false;
                }

                hasher.AppendData(buffer.AsSpan(0, read));
                onBytesHashed?.Invoke(totalRead);
            }

            if (totalRead != expectedBytes)
            {
                return false;
            }

            Span<byte> actualHash = stackalloc byte[32];
            hasher.GetHashAndReset(actualHash);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHashBytes.Span);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }

            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long TryGetFileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : -1L;
        }
        catch (IOException)
        {
            return -1L;
        }
        catch (UnauthorizedAccessException)
        {
            return -1L;
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static void EnsureContainedIn(string fullCandidate, string parentWithSeparator, string modelId)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullCandidate.StartsWith(parentWithSeparator, comparison))
        {
            throw new ModelCatalogValidationException([$"Resolved path for model '{modelId}' escapes the model store root."]);
        }
    }
}
