using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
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

    /// <summary>Temporary archive file name kept inside staging while downloading an archive-backed pack.</summary>
    internal const string StagedArchiveFileName = ".archive.tar.bz2";

    /// <summary>Suffix used for per-model staging directories (<c>.&lt;id&gt;.staging</c>) under <see cref="RootDirectory"/>.</summary>
    public const string StagingDirectorySuffix = ".staging";

    /// <summary>Maximum allowed byte size of an installed pack manifest file (64 KiB).</summary>
    public const int MaxManifestBytes = 64 * 1024;

    /// <summary>Schema version written into installed pack manifests.</summary>
    internal const int ManifestSchemaVersion = 1;

    private const int MaxUninstallDepth = 64;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        WriteIndented = true,
    };

    private readonly string _rootWithSeparator;

    public ModelStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory.Trim());
        _rootWithSeparator = EnsureTrailingSeparator(RootDirectory);
    }

    public string RootDirectory { get; }

    internal string RootWithSeparator => _rootWithSeparator;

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

    /// <summary>
    /// Returns the canonical final model path inside <see cref="RootDirectory"/>: the model file path for legacy
    /// single-file entries, or the model pack directory for multi-file and unpublished entries.
    /// </summary>
    public string GetModelPath(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.IsPublished || entry.IsMultiFile)
        {
            return GetModelDirectory(entry);
        }

        if (!ModelCatalogValidator.IsValidFileName(entry.FileName))
        {
            throw new ModelCatalogValidationException([$"Unsafe file name '{entry.FileName}' for model '{entry.Id}'."]);
        }

        string modelDir = GetModelDirectory(entry);
        string candidate = Path.GetFullPath(Path.Combine(modelDir, entry.FileName));
        EnsureContainedIn(candidate, EnsureTrailingSeparator(modelDir), entry.Id);
        return candidate;
    }

    /// <summary>
    /// Returns the canonical resumable partial path for <paramref name="entry"/>: the <c>.part</c> file path for
    /// legacy single-file entries, or the staging directory path for multi-file and unpublished entries.
    /// </summary>
    public string GetPartialPath(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return !entry.IsPublished || entry.IsMultiFile
            ? GetStagingDirectory(entry)
            : GetModelPath(entry) + PartialFileSuffix;
    }

    /// <summary>
    /// Performs a fast filesystem metadata check without hashing model weights.
    /// A <c>.part</c> file or staging directory is never reported as installed; a multi-file pack missing its
    /// manifest or any file (or with wrong byte lengths) is reported as <see cref="ModelInstallState.Corrupt"/>.
    /// </summary>
    public ModelInstallInfo GetInstallInfo(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!entry.IsPublished)
        {
            return new ModelInstallInfo(
                entry.Id,
                ModelInstallState.NotPublished,
                GetModelDirectory(entry),
                GetStagingDirectory(entry),
                0L,
                0L,
                0L);
        }

        if (entry.IsMultiFile)
        {
            return GetPackInstallInfo(entry);
        }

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
    /// Streams all installed model files through SHA-256 using a fixed 80 KiB pooled buffer (no whole-file buffering)
    /// and compares every 32-byte digest in constant time.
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

        if (entry.IsMultiFile)
        {
            IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
            for (int i = 0; i < files.Count; i++)
            {
                ModelCatalogFile file = files[i];
                string filePath = GetPackFilePath(entry, file.Name);
                if (IsSymbolicLinkOrReparsePoint(filePath))
                {
                    return info with { State = ModelInstallState.Corrupt };
                }

                byte[] fileHash = Convert.FromHexString(file.Sha256);
                bool fileMatches = await VerifyFileHashAsync(
                    filePath,
                    file.Bytes,
                    fileHash,
                    onBytesHashed: null,
                    cancellationToken).ConfigureAwait(false);
                if (!fileMatches)
                {
                    return info with { State = ModelInstallState.Corrupt };
                }
            }

            return info with { State = ModelInstallState.Verified };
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

    /// <summary>
    /// Safely uninstalls <paramref name="entry"/>, removing installed files/directories and any staging artifacts.
    /// Validates paths against traversal, never follows symlinks or directory junctions, and is idempotent.
    /// </summary>
    public bool Delete(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!entry.IsPublished || entry.IsMultiFile)
        {
            string modelDir = GetModelDirectory(entry);
            string stagingDir = GetStagingDirectory(entry);
            bool removed = SafeDeleteDirectoryNoFollow(modelDir, _rootWithSeparator);
            removed |= SafeDeleteDirectoryNoFollow(stagingDir, _rootWithSeparator);
            return removed;
        }

        string finalPath = GetModelPath(entry);
        string partPath = finalPath + PartialFileSuffix;
        string legacyDir = Path.GetDirectoryName(finalPath)!;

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
            if (IsSymbolicLinkOrReparsePoint(legacyDir))
            {
                removedAny |= TryUnlinkPath(legacyDir);
            }
            else if (Directory.Exists(legacyDir) && !Directory.EnumerateFileSystemEntries(legacyDir).Any())
            {
                Directory.Delete(legacyDir, recursive: false);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        removedAny |= SafeDeleteDirectoryNoFollow(GetStagingDirectory(entry), _rootWithSeparator);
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
                bufferSize: 0,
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

    internal static string SerializeManifest(ModelCatalogEntry entry)
    {
        IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
        var manifestFiles = new InstalledPackFile[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            ModelCatalogFile file = files[i];
            manifestFiles[i] = new InstalledPackFile(file.Name, file.Bytes, file.Sha256.ToLowerInvariant());
        }

        var manifest = new InstalledPackManifest(ManifestSchemaVersion, entry.Id, manifestFiles);
        return JsonSerializer.Serialize(manifest, ManifestJsonOptions);
    }

    internal static bool HasValidManifest(string packDirectory, ModelCatalogEntry entry)
    {
        string manifestPath = Path.Combine(packDirectory, ManifestFileName);
        if (IsSymbolicLinkOrReparsePoint(manifestPath))
        {
            return false;
        }

        long length = TryGetFileLength(manifestPath);
        if (length <= 0 || length > MaxManifestBytes)
        {
            return false;
        }

        InstalledPackManifest? manifest;
        try
        {
            string json = File.ReadAllText(manifestPath);
            manifest = JsonSerializer.Deserialize<InstalledPackManifest>(json, ManifestJsonOptions);
        }
        catch (JsonException)
        {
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

        if (manifest is null
            || manifest.SchemaVersion != ManifestSchemaVersion
            || !string.Equals(manifest.ModelId, entry.Id, StringComparison.OrdinalIgnoreCase)
            || manifest.Files is null)
        {
            return false;
        }

        IReadOnlyList<ModelCatalogFile> expectedFiles = entry.GetFiles();
        if (manifest.Files.Count != expectedFiles.Count)
        {
            return false;
        }

        var byName = new Dictionary<string, InstalledPackFile>(manifest.Files.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < manifest.Files.Count; i++)
        {
            InstalledPackFile? item = manifest.Files[i];
            if (item is null || string.IsNullOrEmpty(item.Name) || !byName.TryAdd(item.Name, item))
            {
                return false;
            }
        }

        for (int i = 0; i < expectedFiles.Count; i++)
        {
            ModelCatalogFile expected = expectedFiles[i];
            if (!byName.TryGetValue(expected.Name, out InstalledPackFile? actual)
                || !string.Equals(actual.Name, expected.Name, StringComparison.Ordinal)
                || actual.Bytes != expected.Bytes
                || !string.Equals(actual.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsSymbolicLinkOrReparsePoint(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null)
            {
                return true;
            }

            FileAttributes attrs = info.Attributes;
            return attrs != (FileAttributes)(-1) && (attrs & FileAttributes.ReparsePoint) != 0;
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

    internal static bool TryUnlinkPath(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: false);
                return true;
            }

            if (File.Exists(path) || IsSymbolicLinkOrReparsePoint(path))
            {
                try
                {
                    File.Delete(path);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Directory.Delete(path, recursive: false);
                    return true;
                }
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

    internal static bool SafeDeleteDirectoryNoFollow(string targetPath, string expectedRootWithSeparator)
    {
        string fullPath = Path.GetFullPath(targetPath);
        EnsureContainedIn(fullPath, expectedRootWithSeparator, Path.GetFileName(fullPath));

        if (IsSymbolicLinkOrReparsePoint(fullPath))
        {
            return TryUnlinkPath(fullPath);
        }

        if (!Directory.Exists(fullPath))
        {
            return TryDeleteFile(fullPath);
        }

        try
        {
            var stack = new Stack<(string Dir, int Depth, bool ChildrenQueued)>();
            stack.Push((fullPath, 0, false));

            while (stack.Count > 0)
            {
                (string dir, int depth, bool childrenQueued) = stack.Pop();
                if (childrenQueued)
                {
                    Directory.Delete(dir, recursive: false);
                    continue;
                }

                stack.Push((dir, depth, true));
                foreach (string child in Directory.EnumerateFileSystemEntries(dir))
                {
                    if (IsSymbolicLinkOrReparsePoint(child))
                    {
                        TryUnlinkPath(child);
                    }
                    else if (Directory.Exists(child))
                    {
                        if (depth < MaxUninstallDepth)
                        {
                            stack.Push((child, depth + 1, false));
                        }
                    }
                    else
                    {
                        File.Delete(child);
                    }
                }
            }

            return true;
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

    private ModelInstallInfo GetPackInstallInfo(ModelCatalogEntry entry)
    {
        string finalDir = GetModelDirectory(entry);
        string stagingDir = GetStagingDirectory(entry);
        long expectedTotal = entry.TotalBytes;
        long partialBytes = SumStagingBytes(stagingDir, entry);

        if (IsSymbolicLinkOrReparsePoint(finalDir))
        {
            return new ModelInstallInfo(entry.Id, ModelInstallState.Corrupt, finalDir, stagingDir, expectedTotal, 0L, partialBytes);
        }

        if (Directory.Exists(finalDir))
        {
            bool manifestValid = HasValidManifest(finalDir, entry);
            IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
            bool allMatch = manifestValid && files.Count > 0;
            long existingBytes = 0;

            for (int i = 0; i < files.Count; i++)
            {
                ModelCatalogFile file = files[i];
                string filePath = GetPackFilePath(entry, file.Name);
                if (IsSymbolicLinkOrReparsePoint(filePath))
                {
                    allMatch = false;
                    continue;
                }

                long len = TryGetFileLength(filePath);
                if (len < 0)
                {
                    allMatch = false;
                    continue;
                }

                existingBytes += len;
                if (len != file.Bytes)
                {
                    allMatch = false;
                }
            }

            ModelInstallState state = allMatch ? ModelInstallState.Installed : ModelInstallState.Corrupt;
            return new ModelInstallInfo(entry.Id, state, finalDir, stagingDir, expectedTotal, existingBytes, partialBytes);
        }

        if (Directory.Exists(stagingDir) && !IsSymbolicLinkOrReparsePoint(stagingDir)
            && (partialBytes > 0 || HasAnyEntries(stagingDir)))
        {
            return new ModelInstallInfo(entry.Id, ModelInstallState.Partial, finalDir, stagingDir, expectedTotal, 0L, partialBytes);
        }

        return new ModelInstallInfo(entry.Id, ModelInstallState.NotInstalled, finalDir, stagingDir, expectedTotal, 0L, 0L);
    }

    private static long SumStagingBytes(string stagingDir, ModelCatalogEntry entry)
    {
        if (!Directory.Exists(stagingDir) || IsSymbolicLinkOrReparsePoint(stagingDir))
        {
            return 0L;
        }

        string stagingWithSep = EnsureTrailingSeparator(stagingDir);
        long total = 0;

        if (entry.IsArchivePack)
        {
            string archivePartPath = Path.GetFullPath(Path.Combine(stagingDir, StagedArchiveFileName + PartialFileSuffix));
            EnsureContainedIn(archivePartPath, stagingWithSep, entry.Id);
            long archivePartLen = !IsSymbolicLinkOrReparsePoint(archivePartPath) ? TryGetFileLength(archivePartPath) : -1L;
            return Math.Max(0L, archivePartLen);
        }

        IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
        for (int i = 0; i < files.Count; i++)
        {
            string fileName = files[i].Name;
            if (!ModelCatalogValidator.IsValidFileName(fileName))
            {
                throw new ModelCatalogValidationException([$"Unsafe file name '{fileName}' for model '{entry.Id}'."]);
            }

            string stagedPath = Path.GetFullPath(Path.Combine(stagingDir, fileName));
            EnsureContainedIn(stagedPath, stagingWithSep, entry.Id);

            long fileLen = !IsSymbolicLinkOrReparsePoint(stagedPath) ? TryGetFileLength(stagedPath) : -1L;
            if (fileLen > 0)
            {
                total += fileLen;
                continue;
            }

            string partPath = stagedPath + PartialFileSuffix;
            long partLen = !IsSymbolicLinkOrReparsePoint(partPath) ? TryGetFileLength(partPath) : -1L;
            if (partLen > 0)
            {
                total += partLen;
            }
        }

        return total;
    }

    private static bool HasAnyEntries(string directory)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(directory).Any();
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

    internal static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private sealed record InstalledPackManifest(
        int SchemaVersion,
        string ModelId,
        IReadOnlyList<InstalledPackFile> Files);

    private sealed record InstalledPackFile(
        string Name,
        long Bytes,
        string Sha256);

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
