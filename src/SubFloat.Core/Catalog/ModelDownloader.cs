using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace SubFloat.Core.Catalog;

/// <summary>
/// Streaming, resuming, integrity-verifying model downloader (SPEC §4.5).
/// <para>
/// Resource bounds:
/// <list type="bullet">
/// <item>Streaming I/O uses a single fixed 80 KiB (<see cref="CopyBufferSizeBytes"/>) buffer rented from <see cref="ArrayPool{T}.Shared"/>; no whole-file buffering.</item>
/// <item>No background polling timers; all timeouts and retries use the injected <see cref="TimeProvider"/> and are released immediately when idle.</item>
/// <item>Progress callbacks are throttled by <see cref="ModelDownloaderOptions.ProgressReportInterval"/> with smoothed EMA speed and capped ETA.</item>
/// <item>Redirects are bounded by <see cref="ModelDownloaderOptions.MaxRedirects"/> and restricted strictly to <c>https://</c>.</item>
/// </list>
/// </para>
/// </summary>
public sealed class ModelDownloader : IDisposable
{
    /// <summary>Fixed streaming copy and verification buffer size (80 KiB = 81,920 bytes).</summary>
    public const int CopyBufferSizeBytes = 80 * 1024;

    /// <summary>
    /// Backoff between attempts to install the verified <c>.part</c> file (fsync + rename), in milliseconds.
    /// Windows refuses the rename while an antivirus scanner, indexer or a running engine holds the file open.
    /// </summary>
    internal static readonly int[] InstallRetryDelaysMs = [50, 100, 250, 500, 1000];

    private static readonly TimeSpan MaxEstimatedRemaining = TimeSpan.FromDays(365);

    private readonly ModelStore _store;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ModelDownloaderOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IDiskSpaceProvider _diskSpaceProvider;
    private readonly ILicenceAcceptanceStore? _licenceStore;
    private readonly Lock _inFlightGate = new();
    private readonly Dictionary<string, InFlightDownload> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal IModelFileOperations FileOperations { get; init; } = ModelFileOperations.Instance;

    public ModelDownloader(
        ModelStore store,
        HttpMessageHandler? httpHandler = null,
        bool disposeHandler = false,
        ModelDownloaderOptions? options = null,
        TimeProvider? timeProvider = null,
        IDiskSpaceProvider? diskSpaceProvider = null,
        ILicenceAcceptanceStore? licenceAcceptanceStore = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _options = (options ?? new ModelDownloaderOptions()).Normalize();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _diskSpaceProvider = diskSpaceProvider ?? DriveInfoDiskSpaceProvider.Instance;
        _licenceStore = licenceAcceptanceStore;

        if (httpHandler is null)
        {
            var defaultHandler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            _httpClient = new HttpClient(defaultHandler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }
        else
        {
            _httpClient = new HttpClient(httpHandler, disposeHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        _ownsHttpClient = true;
    }

    public ModelDownloader(
        ModelStore store,
        HttpClient httpClient,
        ModelDownloaderOptions? options = null,
        TimeProvider? timeProvider = null,
        IDiskSpaceProvider? diskSpaceProvider = null,
        ILicenceAcceptanceStore? licenceAcceptanceStore = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(httpClient);
        _store = store;
        _httpClient = httpClient;
        _ownsHttpClient = false;
        _options = (options ?? new ModelDownloaderOptions()).Normalize();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _diskSpaceProvider = diskSpaceProvider ?? DriveInfoDiskSpaceProvider.Instance;
        _licenceStore = licenceAcceptanceStore;
    }

    /// <summary>
    /// Downloads, verifies, and atomically installs <paramref name="entry"/> into <see cref="ModelStore"/>.
    /// Resumes from any valid existing <c>.part</c> file, cleans up corrupt files on size/hash mismatch,
    /// and preserves a resumable <c>.part</c> file when cancelled.
    /// Every failure surfaces as <see cref="ModelDownloadException"/> (or <see cref="OperationCanceledException"/> on cancellation).
    /// <para>
    /// Concurrent calls for the same entry share one transfer (single flight per model id) and each caller receives its
    /// own progress. Cancelling one caller detaches only that caller; when the last caller cancels, the transfer stops
    /// and the call returns once the resumable <c>.part</c> file has settled on disk.
    /// </para>
    /// </summary>
    public async Task<string> DownloadAsync(
        ModelCatalogEntry entry,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entry);
        ModelCatalogValidator.ValidateEntryAndThrow(entry);

        if (!entry.IsPublished)
        {
            throw new ModelDownloadException(
                ModelDownloadErrorKind.NotPublished,
                entry.Id,
                $"Model '{entry.Id}' is cataloged as unpublished and has no hosted files to download yet.");
        }

        if (_licenceStore is not null && !_licenceStore.HasAccepted(entry))
        {
            throw new ModelDownloadException(
                ModelDownloadErrorKind.LicenceNotAccepted,
                entry.Id,
                $"Licence '{entry.Licence}' must be accepted before downloading model '{entry.Id}'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        while (true)
        {
            InFlightDownload? flight = null;
            ModelDownloadProgress? completedProgress = null;
            Task? previous = null;
            lock (_inFlightGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_inFlight.TryGetValue(entry.Id, out InFlightDownload? existing))
                {
                    if (!existing.IsAbandoned && existing.Entry == entry)
                    {
                        existing.AddWaiter(progress, out completedProgress);
                        flight = existing;
                    }
                    else
                    {
                        // A stopping transfer, or a different catalog revision of the same id: let it release the files first.
                        previous = existing.Completion;
                    }
                }
                else
                {
                    flight = new InFlightDownload(entry, _inFlightGate);
                    flight.AddWaiter(progress, out completedProgress);
                    _inFlight.Add(entry.Id, flight);
                    flight.Completion = Task.Run(() => RunFlightAsync(flight));
                }
            }

            if (flight is not null)
            {
                return await AwaitFlightAsync(flight, progress, completedProgress, cancellationToken).ConfigureAwait(false);
            }

            await previous!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Number of transfers currently running; entries are removed as soon as a transfer ends.</summary>
    internal int InFlightCount
    {
        get
        {
            lock (_inFlightGate)
            {
                return _inFlight.Count;
            }
        }
    }

    public void Dispose()
    {
        InFlightDownload[] active;
        lock (_inFlightGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            active = [.. _inFlight.Values];
            for (int i = 0; i < active.Length; i++)
            {
                active[i].IsAbandoned = true;
            }
        }

        // Cancel active flights outside the gate so cancellation callbacks never run under _inFlightGate.
        for (int i = 0; i < active.Length; i++)
        {
            active[i].Cancellation.Cancel();
        }

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    /// <summary>
    /// Recognises "no space left on device" (and quota exceeded) from the platform error code carried by the <see cref="IOException"/>.
    /// </summary>
    internal static bool IsDiskFull(Exception exception)
    {
        if (exception is not IOException io)
        {
            return false;
        }

        int hr = io.HResult;
        if (OperatingSystem.IsWindows())
        {
            // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
            return hr == unchecked((int)0x80070070) || hr == unchecked((int)0x80070027);
        }

        // On Unix the runtime stores the raw errno: ENOSPC = 28; EDQUOT = 122 (Linux) / 69 (macOS, BSD).
        return hr == 28 || hr == (OperatingSystem.IsLinux() ? 122 : 69);
    }

    private async Task<string> RunFlightAsync(InFlightDownload flight)
    {
        try
        {
            return await DownloadCoreAsync(flight.Entry, flight, flight.Cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw LocalFileFailure(flight.Entry, ex, "accessing the model files");
        }
        finally
        {
            lock (_inFlightGate)
            {
                flight.IsFinished = true;
                if (_inFlight.TryGetValue(flight.Entry.Id, out InFlightDownload? current) && ReferenceEquals(current, flight))
                {
                    _inFlight.Remove(flight.Entry.Id);
                }
            }
        }
    }

    private async Task<string> AwaitFlightAsync(
        InFlightDownload flight,
        IProgress<ModelDownloadProgress>? progress,
        ModelDownloadProgress? completedProgress,
        CancellationToken cancellationToken)
    {
        try
        {
            string result = await flight.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (completedProgress.HasValue && progress is not null)
            {
                progress.Report(completedProgress.Value);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            bool lastWaiter;
            lock (_inFlightGate)
            {
                flight.RemoveWaiter(progress);
                lastWaiter = flight.Waiters == 0 && !flight.IsFinished;
                if (lastWaiter)
                {
                    flight.IsAbandoned = true;
                }
            }

            if (lastWaiter)
            {
                // Cancel outside the lock: cancellation callbacks may run the transfer's continuations inline.
                await flight.Cancellation.CancelAsync().ConfigureAwait(false);
                await ((Task)flight.Completion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            throw;
        }
    }

    private async Task<string> DownloadCoreAsync(
        ModelCatalogEntry entry,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (entry.IsArchivePack)
        {
            return await DownloadArchivePackCoreAsync(entry, progress, cancellationToken).ConfigureAwait(false);
        }

        if (entry.IsMultiFile)
        {
            return await DownloadPackCoreAsync(entry, progress, cancellationToken).ConfigureAwait(false);
        }

        string finalPath = _store.GetModelPath(entry);
        string partPath = _store.GetPartialPath(entry);
        string modelDir = Path.GetDirectoryName(finalPath)!;
        byte[] expectedHashBytes = Convert.FromHexString(entry.Sha256);
        var progressTracker = new ProgressTracker(entry.Id, entry.Bytes, _options, _timeProvider, progress);

        // Short-circuit if the final model is already installed and passes full SHA-256 verification.
        if (File.Exists(finalPath))
        {
            bool alreadyValid = await VerifyLocalFileAsync(entry, finalPath, entry.Bytes, expectedHashBytes, progressTracker, 0L, cancellationToken).ConfigureAwait(false);

            if (alreadyValid)
            {
                ModelStore.TryDeleteFile(partPath);
                ReportPhase(progress, entry.Id, entry.Bytes, ModelDownloadPhase.Completed, entry.Bytes, 0, TimeSpan.Zero);
                return finalPath;
            }

            // Existing final file is corrupt; remove it before re-downloading.
            ModelStore.TryDeleteFile(finalPath);
        }

        Directory.CreateDirectory(modelDir);

        long resumeOffset = await InspectExistingPartialAsync(
            entry,
            partPath,
            finalPath,
            expectedHashBytes,
            progressTracker,
            progress,
            cancellationToken).ConfigureAwait(false);

        if (resumeOffset == entry.Bytes)
        {
            return finalPath;
        }

        EnsureSufficientDiskSpace(entry.Id, modelDir, Math.Max(0L, entry.Bytes - resumeOffset));

        ReportPhase(progress, entry.Id, entry.Bytes, ModelDownloadPhase.Starting, resumeOffset, 0, null);

        byte[]? inlineSha256 = await DownloadFileToPartAsync(
            entry,
            entry.DownloadUrl,
            entry.Bytes,
            partPath,
            resumeOffset,
            progressBaseOffset: 0L,
            progressTracker,
            cancellationToken).ConfigureAwait(false);

        return await CompleteTransferAsync(
            entry,
            partPath,
            finalPath,
            expectedHashBytes,
            inlineSha256,
            progressTracker,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> DownloadPackCoreAsync(
        ModelCatalogEntry entry,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
        long packTotalBytes = entry.TotalBytes;
        string finalDir = _store.GetModelDirectory(entry);
        string stagingDir = _store.GetStagingDirectory(entry);
        var progressTracker = new ProgressTracker(entry.Id, packTotalBytes, _options, _timeProvider, progress);

        // Short-circuit if the pack directory is already installed with a matching manifest and passes full SHA-256 verification.
        if (Directory.Exists(finalDir)
            && !ModelStore.IsSymbolicLinkOrReparsePoint(finalDir)
            && ModelStore.HasValidManifest(finalDir, entry))
        {
            bool allAlreadyValid = true;
            long verifiedSoFar = 0L;
            for (int i = 0; i < files.Count; i++)
            {
                ModelCatalogFile file = files[i];
                string existingFilePath = _store.GetPackFilePath(entry, file.Name);
                if (ModelStore.IsSymbolicLinkOrReparsePoint(existingFilePath))
                {
                    allAlreadyValid = false;
                    break;
                }

                byte[] expectedHash = Convert.FromHexString(file.Sha256);
                bool valid = await VerifyLocalFileAsync(
                    entry,
                    existingFilePath,
                    file.Bytes,
                    expectedHash,
                    progressTracker,
                    verifiedSoFar,
                    cancellationToken).ConfigureAwait(false);
                if (!valid)
                {
                    allAlreadyValid = false;
                    break;
                }

                verifiedSoFar += file.Bytes;
            }

            if (allAlreadyValid)
            {
                ModelStore.SafeDeleteDirectoryNoFollow(stagingDir, _store.RootWithSeparator);
                ReportPhase(progress, entry.Id, packTotalBytes, ModelDownloadPhase.Completed, packTotalBytes, 0, TimeSpan.Zero);
                return finalDir;
            }
        }

        if (ModelStore.IsSymbolicLinkOrReparsePoint(stagingDir))
        {
            ModelStore.TryUnlinkPath(stagingDir);
        }

        Directory.CreateDirectory(stagingDir);
        CleanUnexpectedStagingEntries(stagingDir, files);

        var fileVerified = new bool[files.Count];
        var fileResumeOffsets = new long[files.Count];
        long verifyBaseOffset = 0L;

        for (int i = 0; i < files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ModelCatalogFile file = files[i];
            byte[] expectedHash = Convert.FromHexString(file.Sha256);
            string stagedFilePath = Path.Combine(stagingDir, file.Name);
            string stagedPartPath = stagedFilePath + ModelStore.PartialFileSuffix;

            if (File.Exists(stagedFilePath) && !ModelStore.IsSymbolicLinkOrReparsePoint(stagedFilePath))
            {
                bool valid = await VerifyLocalFileAsync(
                    entry,
                    stagedFilePath,
                    file.Bytes,
                    expectedHash,
                    progressTracker,
                    verifyBaseOffset,
                    cancellationToken).ConfigureAwait(false);

                if (valid)
                {
                    ModelStore.TryDeleteFile(stagedPartPath);
                    fileVerified[i] = true;
                    fileResumeOffsets[i] = file.Bytes;
                    verifyBaseOffset += file.Bytes;
                    continue;
                }

                ModelStore.TryDeleteFile(stagedFilePath);
            }

            long partLen = ReadCurrentPartLength(stagedPartPath, fallback: 0, long.MaxValue);
            if (partLen > file.Bytes)
            {
                ModelStore.TryDeleteFile(stagedPartPath);
                fileResumeOffsets[i] = 0L;
            }
            else if (partLen == file.Bytes)
            {
                bool valid = await VerifyLocalFileAsync(
                    entry,
                    stagedPartPath,
                    file.Bytes,
                    expectedHash,
                    progressTracker,
                    verifyBaseOffset,
                    cancellationToken).ConfigureAwait(false);

                if (valid)
                {
                    await InstallVerifiedPartAsync(entry, stagedPartPath, stagedFilePath, cancellationToken).ConfigureAwait(false);
                    fileVerified[i] = true;
                    fileResumeOffsets[i] = file.Bytes;
                    verifyBaseOffset += file.Bytes;
                }
                else
                {
                    ModelStore.TryDeleteFile(stagedPartPath);
                    fileResumeOffsets[i] = 0L;
                }
            }
            else
            {
                fileResumeOffsets[i] = partLen;
            }
        }

        long alreadyOnDiskBytes = 0L;
        bool allVerified = true;
        for (int i = 0; i < files.Count; i++)
        {
            alreadyOnDiskBytes += fileResumeOffsets[i];
            if (!fileVerified[i])
            {
                allVerified = false;
            }
        }

        if (!allVerified)
        {
            EnsureSufficientDiskSpace(entry.Id, _store.RootDirectory, Math.Max(0L, packTotalBytes - alreadyOnDiskBytes));
            ReportPhase(progress, entry.Id, packTotalBytes, ModelDownloadPhase.Starting, alreadyOnDiskBytes, 0, null);

            for (int i = 0; i < files.Count; i++)
            {
                if (fileVerified[i])
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                ModelCatalogFile file = files[i];
                byte[] expectedHash = Convert.FromHexString(file.Sha256);
                string stagedFilePath = Path.Combine(stagingDir, file.Name);
                string stagedPartPath = stagedFilePath + ModelStore.PartialFileSuffix;

                long otherFilesBytes = 0L;
                for (int j = 0; j < files.Count; j++)
                {
                    if (j != i)
                    {
                        otherFilesBytes += fileResumeOffsets[j];
                    }
                }

                byte[]? inlineSha256 = await DownloadFileToPartAsync(
                    entry,
                    file.DownloadUrl,
                    file.Bytes,
                    stagedPartPath,
                    fileResumeOffsets[i],
                    otherFilesBytes,
                    progressTracker,
                    cancellationToken).ConfigureAwait(false);

                bool hashValid;
                if (inlineSha256 is not null)
                {
                    ReportPhase(
                        progress,
                        entry.Id,
                        packTotalBytes,
                        ModelDownloadPhase.Verifying,
                        otherFilesBytes + file.Bytes,
                        progressTracker.SmoothedBytesPerSecond,
                        TimeSpan.Zero);
                    hashValid = CryptographicOperations.FixedTimeEquals(inlineSha256, expectedHash);
                }
                else
                {
                    hashValid = await VerifyLocalFileAsync(
                        entry,
                        stagedPartPath,
                        file.Bytes,
                        expectedHash,
                        progressTracker,
                        otherFilesBytes,
                        cancellationToken).ConfigureAwait(false);
                }

                if (!hashValid)
                {
                    ModelStore.TryDeleteFile(stagedPartPath);
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.HashMismatch,
                        entry.Id,
                        $"SHA-256 verification failed for file '{file.Name}' in model '{entry.Id}'; corrupt partial file removed.");
                }

                await InstallVerifiedPartAsync(entry, stagedPartPath, stagedFilePath, cancellationToken).ConfigureAwait(false);
                fileVerified[i] = true;
                fileResumeOffsets[i] = file.Bytes;
            }
        }

        // Write the installed manifest last inside staging, fsync it, then atomically publish the staging directory.
        await WriteAndFlushPackManifestAsync(entry, stagingDir, cancellationToken).ConfigureAwait(false);
        await InstallVerifiedPackDirectoryAsync(entry, stagingDir, finalDir, cancellationToken).ConfigureAwait(false);

        ReportPhase(progress, entry.Id, packTotalBytes, ModelDownloadPhase.Completed, packTotalBytes, progressTracker.SmoothedBytesPerSecond, TimeSpan.Zero);
        return finalDir;
    }

    private async Task<string> DownloadArchivePackCoreAsync(
        ModelCatalogEntry entry,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ModelCatalogArchive archive = entry.Archive!;
        IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
        long archiveBytes = archive.Bytes;
        string finalDir = _store.GetModelDirectory(entry);
        string stagingDir = _store.GetStagingDirectory(entry);
        var progressTracker = new ProgressTracker(entry.Id, archiveBytes, _options, _timeProvider, progress);

        // Short-circuit if the extracted pack directory is already installed with a matching manifest and passes full SHA-256 verification.
        if (Directory.Exists(finalDir)
            && !ModelStore.IsSymbolicLinkOrReparsePoint(finalDir)
            && ModelStore.HasValidManifest(finalDir, entry))
        {
            bool allAlreadyValid = true;
            for (int i = 0; i < files.Count; i++)
            {
                ModelCatalogFile file = files[i];
                string existingFilePath = _store.GetPackFilePath(entry, file.Name);
                if (ModelStore.IsSymbolicLinkOrReparsePoint(existingFilePath))
                {
                    allAlreadyValid = false;
                    break;
                }

                byte[] expectedHash = Convert.FromHexString(file.Sha256);
                bool valid = await ModelStore.VerifyFileHashAsync(
                    existingFilePath,
                    file.Bytes,
                    expectedHash,
                    onBytesHashed: null,
                    cancellationToken).ConfigureAwait(false);
                if (!valid)
                {
                    allAlreadyValid = false;
                    break;
                }
            }

            if (allAlreadyValid)
            {
                ModelStore.SafeDeleteDirectoryNoFollow(stagingDir, _store.RootWithSeparator);
                ReportPhase(progress, entry.Id, archiveBytes, ModelDownloadPhase.Completed, archiveBytes, 0, TimeSpan.Zero);
                return finalDir;
            }
        }

        if (ModelStore.IsSymbolicLinkOrReparsePoint(stagingDir))
        {
            ModelStore.TryUnlinkPath(stagingDir);
        }

        Directory.CreateDirectory(stagingDir);
        string archivePartName = ModelStore.StagedArchiveFileName + ModelStore.PartialFileSuffix;
        CleanUnexpectedArchiveStagingEntries(stagingDir, archivePartName);

        string stagedArchivePartPath = Path.Combine(stagingDir, archivePartName);
        byte[] expectedArchiveHash = Convert.FromHexString(archive.Sha256);
        long resumeOffset = ReadCurrentPartLength(stagedArchivePartPath, fallback: 0, long.MaxValue);
        bool archiveVerified = false;

        if (resumeOffset > archiveBytes)
        {
            ModelStore.TryDeleteFile(stagedArchivePartPath);
            resumeOffset = 0L;
        }
        else if (resumeOffset == archiveBytes)
        {
            bool valid = await VerifyLocalFileAsync(
                entry,
                stagedArchivePartPath,
                archiveBytes,
                expectedArchiveHash,
                progressTracker,
                0L,
                cancellationToken).ConfigureAwait(false);
            if (valid)
            {
                archiveVerified = true;
            }
            else
            {
                ModelStore.TryDeleteFile(stagedArchivePartPath);
                resumeOffset = 0L;
            }
        }

        if (!archiveVerified)
        {
            long remainingArchiveBytes = Math.Max(0L, archiveBytes - resumeOffset);
            long requiredDiskBytes = remainingArchiveBytes > long.MaxValue - entry.InstalledBytes
                ? long.MaxValue
                : remainingArchiveBytes + entry.InstalledBytes;
            EnsureSufficientDiskSpace(entry.Id, _store.RootDirectory, requiredDiskBytes);
            ReportPhase(progress, entry.Id, archiveBytes, ModelDownloadPhase.Starting, resumeOffset, 0, null);

            byte[]? inlineSha256 = await DownloadFileToPartAsync(
                entry,
                archive.DownloadUrl,
                archiveBytes,
                stagedArchivePartPath,
                resumeOffset,
                progressBaseOffset: 0L,
                progressTracker,
                cancellationToken).ConfigureAwait(false);

            bool hashValid;
            if (inlineSha256 is not null)
            {
                ReportPhase(
                    progress,
                    entry.Id,
                    archiveBytes,
                    ModelDownloadPhase.Verifying,
                    archiveBytes,
                    progressTracker.SmoothedBytesPerSecond,
                    TimeSpan.Zero);
                hashValid = CryptographicOperations.FixedTimeEquals(inlineSha256, expectedArchiveHash);
            }
            else
            {
                hashValid = await VerifyLocalFileAsync(
                    entry,
                    stagedArchivePartPath,
                    archiveBytes,
                    expectedArchiveHash,
                    progressTracker,
                    0L,
                    cancellationToken).ConfigureAwait(false);
            }

            if (!hashValid)
            {
                ModelStore.TryDeleteFile(stagedArchivePartPath);
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.HashMismatch,
                    entry.Id,
                    $"SHA-256 verification failed for archive of model '{entry.Id}'; corrupt partial archive removed.");
            }
        }
        else
        {
            EnsureSufficientDiskSpace(entry.Id, _store.RootDirectory, entry.InstalledBytes);
            ReportPhase(progress, entry.Id, archiveBytes, ModelDownloadPhase.Verifying, archiveBytes, 0, TimeSpan.Zero);
        }

        try
        {
            await ModelArchiveExtractor.ExtractTarBz2Async(
                entry,
                stagedArchivePartPath,
                stagingDir,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (ModelDownloadException ex) when (ex.Kind is ModelDownloadErrorKind.ArchiveError
            or ModelDownloadErrorKind.HashMismatch
            or ModelDownloadErrorKind.SizeMismatch)
        {
            ModelStore.TryDeleteFile(stagedArchivePartPath);
            throw;
        }

        ModelStore.TryDeleteFile(stagedArchivePartPath);

        await WriteAndFlushPackManifestAsync(entry, stagingDir, cancellationToken).ConfigureAwait(false);
        await InstallVerifiedPackDirectoryAsync(entry, stagingDir, finalDir, cancellationToken).ConfigureAwait(false);

        ReportPhase(progress, entry.Id, archiveBytes, ModelDownloadPhase.Completed, archiveBytes, progressTracker.SmoothedBytesPerSecond, TimeSpan.Zero);
        return finalDir;
    }

    private void CleanUnexpectedArchiveStagingEntries(string stagingDir, string expectedArchivePartName)
    {
        if (!Directory.Exists(stagingDir))
        {
            return;
        }

        string stagingWithSep = ModelStore.EnsureTrailingSeparator(stagingDir);
        foreach (string child in Directory.EnumerateFileSystemEntries(stagingDir))
        {
            string name = Path.GetFileName(child);
            if (string.Equals(name, expectedArchivePartName, StringComparison.OrdinalIgnoreCase)
                && !ModelStore.IsSymbolicLinkOrReparsePoint(child)
                && File.Exists(child))
            {
                continue;
            }

            ModelStore.SafeDeleteDirectoryNoFollow(child, stagingWithSep);
        }
    }

    private async Task<byte[]?> DownloadFileToPartAsync(
        ModelCatalogEntry entry,
        string downloadUrl,
        long expectedFileBytes,
        string partPath,
        long resumeOffset,
        long progressBaseOffset,
        ProgressTracker progressTracker,
        CancellationToken cancellationToken)
    {
        var initialUri = new Uri(downloadUrl, UriKind.Absolute);
        int consecutiveFailures = 0;
        int totalAttempts = 0;
        int rangeFallbackCount = 0;
        bool sawShortCleanEofWithoutContentLength = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            totalAttempts++;

            long attemptStartOffset = resumeOffset;
            long currentOffset = resumeOffset;
            TimeSpan? retryAfterOverride = null;
            ModelDownloadException? retryableFailure = null;

            try
            {
                // Every byte is already on disk (e.g. an error struck after the last write): never ask the server
                // for an empty range, which it answers with 416. Verify and install what we have.
                if (resumeOffset == expectedFileBytes)
                {
                    return null;
                }

                using HttpResponseMessage response = await SendWithHttpsRedirectsAsync(
                    entry.Id,
                    initialUri,
                    resumeOffset,
                    cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                    && resumeOffset > 0
                    && rangeFallbackCount == 0)
                {
                    ModelStore.TryDeleteFile(partPath);
                    resumeOffset = 0;
                    rangeFallbackCount++;
                    continue;
                }

                if (IsRetryableStatus(response.StatusCode))
                {
                    retryAfterOverride = ParseRetryAfter(response.Headers.RetryAfter);
                    retryableFailure = new ModelDownloadException(
                        ModelDownloadErrorKind.HttpError,
                        entry.Id,
                        $"Server returned HTTP {(int)response.StatusCode} ({response.StatusCode}) for model '{entry.Id}'.",
                        statusCode: response.StatusCode);
                }
                else if (response.StatusCode is not HttpStatusCode.OK and not HttpStatusCode.PartialContent)
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.HttpError,
                        entry.Id,
                        $"Server returned HTTP {(int)response.StatusCode} ({response.StatusCode}) for model '{entry.Id}'.",
                        statusCode: response.StatusCode);
                }
                else
                {
                    RangeDecision decision = EvaluateResponseHeaders(
                        entry.Id,
                        expectedFileBytes,
                        partPath,
                        response,
                        resumeOffset,
                        rangeFallbackCount,
                        out long responseEnd);
                    if (decision == RangeDecision.RestartFromZero)
                    {
                        ModelStore.TryDeleteFile(partPath);
                        resumeOffset = 0;
                        rangeFallbackCount++;
                        continue;
                    }

                    if (decision == RangeDecision.ResetLocalOffsetAndStream)
                    {
                        resumeOffset = 0;
                        attemptStartOffset = 0;
                        currentOffset = 0;
                    }

                    bool freshStart = resumeOffset == 0;
                    bool hasContentLength = response.Content.Headers.ContentLength.HasValue;

                    StreamResult streamResult = await StreamResponseToPartAsync(
                        entry,
                        response,
                        partPath,
                        expectedFileBytes,
                        resumeOffset,
                        progressBaseOffset,
                        freshStart,
                        progressTracker,
                        cancellationToken).ConfigureAwait(false);

                    currentOffset = streamResult.FinalOffset;

                    if (currentOffset == expectedFileBytes)
                    {
                        return streamResult.InlineSha256;
                    }

                    // Stream ended before reaching expectedFileBytes.
                    resumeOffset = currentOffset;

                    if (currentOffset == responseEnd)
                    {
                        // A complete but short 206: keep the .part and request the remainder without a backoff.
                        if (totalAttempts >= _options.MaxTotalAttempts)
                        {
                            throw new ModelDownloadException(
                                ModelDownloadErrorKind.NetworkError,
                                entry.Id,
                                $"Server kept returning partial ranges; stopped at {currentOffset}/{expectedFileBytes} bytes for model '{entry.Id}'. The partial download is kept.",
                                expectedBytes: expectedFileBytes,
                                actualBytes: currentOffset);
                        }

                        consecutiveFailures = 0;
                        continue;
                    }

                    if (!hasContentLength && (currentOffset == attemptStartOffset || sawShortCleanEofWithoutContentLength))
                    {
                        ModelStore.TryDeleteFile(partPath);
                        throw new ModelDownloadException(
                            ModelDownloadErrorKind.SizeMismatch,
                            entry.Id,
                            $"Server ended transfer early at {currentOffset} bytes (expected {expectedFileBytes} bytes) for model '{entry.Id}'.",
                            expectedBytes: expectedFileBytes,
                            actualBytes: currentOffset);
                    }

                    if (!hasContentLength)
                    {
                        sawShortCleanEofWithoutContentLength = true;
                    }

                    retryableFailure = new ModelDownloadException(
                        ModelDownloadErrorKind.NetworkError,
                        entry.Id,
                        $"Transfer interrupted at {currentOffset}/{expectedFileBytes} bytes for model '{entry.Id}'.",
                        expectedBytes: expectedFileBytes,
                        actualBytes: currentOffset);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Preserve resumable .part file and propagate user cancellation immediately.
                throw;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                // Dispose() raced with an in-flight HTTP call; surface cancellation rather than an unwrapped ObjectDisposedException.
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (ModelDownloadException ex) when (ex.Kind == ModelDownloadErrorKind.FileSystemError)
            {
                // Possibly transient (a scanner briefly holding the .part file): retry with backoff.
                resumeOffset = ReadCurrentPartLength(partPath, resumeOffset, expectedFileBytes);
                retryableFailure = ex;
            }
            catch (ModelDownloadException)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                resumeOffset = ReadCurrentPartLength(partPath, resumeOffset, expectedFileBytes);
                retryableFailure = new ModelDownloadException(
                    ModelDownloadErrorKind.Timeout,
                    entry.Id,
                    $"Download timed out for model '{entry.Id}'.",
                    innerException: ex);
            }
            catch (HttpRequestException ex)
            {
                resumeOffset = ReadCurrentPartLength(partPath, resumeOffset, expectedFileBytes);
                retryableFailure = new ModelDownloadException(
                    ModelDownloadErrorKind.NetworkError,
                    entry.Id,
                    $"Network error while downloading model '{entry.Id}': {ex.Message}",
                    innerException: ex);
            }
            catch (IOException ex)
            {
                // Local file I/O is mapped to ModelDownloadException at its call sites, so this is the response stream.
                resumeOffset = ReadCurrentPartLength(partPath, resumeOffset, expectedFileBytes);
                retryableFailure = new ModelDownloadException(
                    ModelDownloadErrorKind.NetworkError,
                    entry.Id,
                    $"I/O error while downloading model '{entry.Id}': {ex.Message}",
                    innerException: ex);
            }

            bool madeProgress = resumeOffset > attemptStartOffset;
            if (madeProgress)
            {
                consecutiveFailures = 0;
            }
            else
            {
                consecutiveFailures++;
            }

            if (consecutiveFailures > _options.MaxRetries || totalAttempts >= _options.MaxTotalAttempts)
            {
                throw retryableFailure!;
            }

            TimeSpan delay = ComputeRetryDelay(madeProgress ? 0 : consecutiveFailures - 1, retryAfterOverride);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> CompleteTransferAsync(
        ModelCatalogEntry entry,
        string partPath,
        string finalPath,
        byte[] expectedHashBytes,
        byte[]? inlineSha256,
        ProgressTracker progressTracker,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        bool hashValid;
        if (inlineSha256 is not null)
        {
            // Hashed while streaming: verification is instant.
            ReportPhase(progress, entry.Id, entry.Bytes, ModelDownloadPhase.Verifying, entry.Bytes, progressTracker.SmoothedBytesPerSecond, TimeSpan.Zero);
            hashValid = CryptographicOperations.FixedTimeEquals(inlineSha256, expectedHashBytes);
        }
        else
        {
            hashValid = await VerifyLocalFileAsync(entry, partPath, entry.Bytes, expectedHashBytes, progressTracker, 0L, cancellationToken).ConfigureAwait(false);
        }

        if (!hashValid)
        {
            ModelStore.TryDeleteFile(partPath);
            throw new ModelDownloadException(
                ModelDownloadErrorKind.HashMismatch,
                entry.Id,
                $"SHA-256 verification failed for model '{entry.Id}'; corrupt partial file removed.");
        }

        await InstallVerifiedPartAsync(entry, partPath, finalPath, cancellationToken).ConfigureAwait(false);
        ReportPhase(progress, entry.Id, entry.Bytes, ModelDownloadPhase.Completed, entry.Bytes, progressTracker.SmoothedBytesPerSecond, TimeSpan.Zero);
        return finalPath;
    }

    /// <summary>
    /// Flushes the verified <c>.part</c> file to stable storage and renames it over the final path, retrying
    /// with <see cref="InstallRetryDelaysMs"/> backoff on the injected <see cref="TimeProvider"/>. On final failure
    /// the verified <c>.part</c> file is left in place and <see cref="ModelDownloadErrorKind.InstallFailed"/> is thrown.
    /// </summary>
    private Task InstallVerifiedPartAsync(
        ModelCatalogEntry entry,
        string partPath,
        string finalPath,
        CancellationToken cancellationToken) =>
        RetryInstallAsync(
            entry,
            () =>
            {
                FileOperations.FlushToDisk(partPath);
                FileOperations.Move(partPath, finalPath);
            },
            cancellationToken);

    /// <summary>
    /// Writes the installed pack manifest to a temporary file inside <paramref name="stagingDir"/>, flushes it to
    /// stable storage, and atomically renames it to <see cref="ModelStore.ManifestFileName"/>.
    /// </summary>
    private async Task WriteAndFlushPackManifestAsync(
        ModelCatalogEntry entry,
        string stagingDir,
        CancellationToken cancellationToken)
    {
        string manifestPath = Path.Combine(stagingDir, ModelStore.ManifestFileName);
        string tempPath = manifestPath + ".tmp";
        string json = ModelStore.SerializeManifest(entry);
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);

        try
        {
            await using Stream stream = FileOperations.OpenPartForWrite(tempPath, 0);
            await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw LocalFileFailure(entry, ex, "writing the pack manifest");
        }

        await RetryInstallAsync(
            entry,
            () =>
            {
                FileOperations.FlushToDisk(tempPath);
                FileOperations.Move(tempPath, manifestPath);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically publishes <paramref name="stagingDir"/> to <paramref name="finalDir"/> using the same bounded
    /// <see cref="InstallRetryDelaysMs"/> retry seam as single-file installs. On final failure, the verified staging
    /// directory is kept intact and <see cref="ModelDownloadErrorKind.InstallFailed"/> is thrown.
    /// </summary>
    private Task InstallVerifiedPackDirectoryAsync(
        ModelCatalogEntry entry,
        string stagingDir,
        string finalDir,
        CancellationToken cancellationToken) =>
        RetryInstallAsync(
            entry,
            () => FileOperations.MoveDirectory(stagingDir, finalDir),
            cancellationToken);

    private async Task RetryInstallAsync(
        ModelCatalogEntry entry,
        Action installAction,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                installAction();
                return;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw LocalFileFailure(entry, ex, "installing the verified download");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= InstallRetryDelaysMs.Length)
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.InstallFailed,
                        entry.Id,
                        $"The verified download of model '{entry.Id}' could not be moved into place; another program may be using the file. "
                        + $"The verified staged files are kept and are installed on the next attempt without downloading again. ({ex.Message})",
                        innerException: ex);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(InstallRetryDelaysMs[attempt]), _timeProvider, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static void CleanUnexpectedStagingEntries(string stagingDir, IReadOnlyList<ModelCatalogFile> files)
    {
        var allowed = new HashSet<string>(files.Count * 2, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            allowed.Add(files[i].Name);
            allowed.Add(files[i].Name + ModelStore.PartialFileSuffix);
        }

        string stagingWithSep = ModelStore.EnsureTrailingSeparator(stagingDir);
        foreach (string path in Directory.EnumerateFileSystemEntries(stagingDir))
        {
            string name = Path.GetFileName(path);
            if (!allowed.Contains(name))
            {
                ModelStore.SafeDeleteDirectoryNoFollow(path, stagingWithSep);
            }
        }
    }

    private static async Task<bool> VerifyLocalFileAsync(
        ModelCatalogEntry entry,
        string filePath,
        long expectedBytes,
        byte[] expectedHashBytes,
        ProgressTracker progressTracker,
        long verifyBaseOffset,
        CancellationToken cancellationToken)
    {
        progressTracker.BeginVerifying(verifyBaseOffset);
        try
        {
            return await ModelStore.VerifyFileHashAsync(
                filePath,
                expectedBytes,
                expectedHashBytes,
                progressTracker.HashProgressCallback,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw LocalFileFailure(entry, ex, "verifying the downloaded file");
        }
    }

    private static ModelDownloadException LocalFileFailure(ModelCatalogEntry entry, Exception exception, string action) =>
        IsDiskFull(exception)
            ? new ModelDownloadException(
                ModelDownloadErrorKind.DiskFull,
                entry.Id,
                $"The disk is full while {action} for model '{entry.Id}'. The partial download is kept and resumes once space is freed.",
                innerException: exception)
            : new ModelDownloadException(
                ModelDownloadErrorKind.FileSystemError,
                entry.Id,
                $"File system error while {action} for model '{entry.Id}': {exception.Message}",
                innerException: exception);

    private async Task<long> InspectExistingPartialAsync(
        ModelCatalogEntry entry,
        string partPath,
        string finalPath,
        byte[] expectedHashBytes,
        ProgressTracker progressTracker,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        long partLen = ReadCurrentPartLength(partPath, fallback: 0, long.MaxValue);
        if (partLen > entry.Bytes)
        {
            ModelStore.TryDeleteFile(partPath);
            return 0;
        }

        if (partLen == entry.Bytes)
        {
            bool valid = await VerifyLocalFileAsync(entry, partPath, entry.Bytes, expectedHashBytes, progressTracker, 0L, cancellationToken).ConfigureAwait(false);

            if (valid)
            {
                await InstallVerifiedPartAsync(entry, partPath, finalPath, cancellationToken).ConfigureAwait(false);
                ReportPhase(progress, entry.Id, entry.Bytes, ModelDownloadPhase.Completed, entry.Bytes, 0, TimeSpan.Zero);
                return entry.Bytes;
            }

            ModelStore.TryDeleteFile(partPath);
            return 0;
        }

        return partLen;
    }

    private void EnsureSufficientDiskSpace(string modelId, string targetDir, long remainingBytes)
    {
        long clampedRemaining = Math.Max(0L, remainingBytes);
        long requiredBytes = clampedRemaining > long.MaxValue - _options.DiskSpaceMarginBytes
            ? long.MaxValue
            : clampedRemaining + _options.DiskSpaceMarginBytes;
        long availableBytes;
        try
        {
            availableBytes = _diskSpaceProvider.GetAvailableFreeSpace(targetDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            // Free space is unknown (e.g. a UNC share): skip the pre-check. A full disk during the transfer
            // still surfaces as DiskFull and keeps the resumable .part file.
            return;
        }

        if (availableBytes < requiredBytes)
        {
            throw new ModelDownloadException(
                ModelDownloadErrorKind.InsufficientDiskSpace,
                modelId,
                $"Insufficient disk space for model '{modelId}': requires {requiredBytes} bytes, available {availableBytes} bytes.",
                requiredBytes: requiredBytes,
                availableBytes: availableBytes);
        }
    }

    private async Task<HttpResponseMessage> SendWithHttpsRedirectsAsync(
        string modelId,
        Uri initialUri,
        long resumeOffset,
        CancellationToken cancellationToken)
    {
        Uri currentUri = initialUri;

        for (int redirectCount = 0; ; redirectCount++)
        {
            EnsureHttpsUri(modelId, currentUri);

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (resumeOffset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(resumeOffset, null);
            }

            using var timeoutCts = _options.ReadTimeout == Timeout.InfiniteTimeSpan
                ? null
                : new CancellationTokenSource(_options.ReadTimeout, _timeProvider);
            using var linkedCts = timeoutCts is null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);

            // Defense in depth: catch insecure downgrades even if a caller injected an auto-redirecting HttpClient.
            Uri? effectiveUri = response.RequestMessage?.RequestUri;
            if (effectiveUri is not null && !IsStrictHttpsUri(effectiveUri))
            {
                response.Dispose();
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.InsecureUrl,
                    modelId,
                    $"Refused non-HTTPS response URI '{SanitizeUriForMessage(effectiveUri)}' for model '{modelId}'.");
            }

            if (!IsRedirectStatus(response.StatusCode))
            {
                return response;
            }

            Uri? location = response.Headers.Location;
            HttpStatusCode statusCode = response.StatusCode;
            response.Dispose();

            if (location is null)
            {
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.HttpError,
                    modelId,
                    $"Redirect response {(int)statusCode} lacked a Location header for model '{modelId}'.",
                    statusCode: statusCode);
            }

            if (redirectCount >= _options.MaxRedirects)
            {
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.TooManyRedirects,
                    modelId,
                    $"Exceeded maximum redirect count ({_options.MaxRedirects}) while downloading model '{modelId}'.",
                    statusCode: statusCode);
            }

            Uri? nextUri;
            if (location.IsAbsoluteUri)
            {
                nextUri = location;
            }
            else if (!Uri.TryCreate(currentUri, location, out nextUri))
            {
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.InsecureUrl,
                    modelId,
                    $"Redirect Location header could not be resolved safely for model '{modelId}'.",
                    statusCode: statusCode);
            }

            EnsureHttpsUri(modelId, nextUri);
            currentUri = nextUri;
        }
    }

    private static RangeDecision EvaluateResponseHeaders(
        string modelId,
        long expectedFileBytes,
        string partPath,
        HttpResponseMessage response,
        long resumeOffset,
        int rangeFallbackCount,
        out long responseEnd)
    {
        long? contentLength = response.Content.Headers.ContentLength;
        responseEnd = expectedFileBytes;

        if (response.StatusCode == HttpStatusCode.OK)
        {
            if (contentLength.HasValue && contentLength.Value != expectedFileBytes)
            {
                ModelStore.TryDeleteFile(partPath);
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.SizeMismatch,
                    modelId,
                    $"Server declared {contentLength.Value} bytes, expected {expectedFileBytes} bytes for model '{modelId}'.",
                    expectedBytes: expectedFileBytes,
                    actualBytes: contentLength.Value);
            }

            return resumeOffset > 0
                ? RangeDecision.ResetLocalOffsetAndStream
                : RangeDecision.StreamAsRequested;
        }

        // 206 Partial Content
        ContentRangeHeaderValue? contentRange = response.Content.Headers.ContentRange;
        if (contentRange is null
            || !string.Equals(contentRange.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            || contentRange.From is not long rangeFrom
            || contentRange.To is not long rangeTo
            || rangeTo < rangeFrom
            || rangeTo >= expectedFileBytes)
        {
            if (resumeOffset > 0 && rangeFallbackCount == 0)
            {
                return RangeDecision.RestartFromZero;
            }

            ModelStore.TryDeleteFile(partPath);
            throw new ModelDownloadException(
                ModelDownloadErrorKind.SizeMismatch,
                modelId,
                $"Server returned 206 Partial Content without a valid byte Content-Range header for model '{modelId}'.",
                expectedBytes: expectedFileBytes);
        }

        if (contentRange.Length.HasValue && contentRange.Length.Value != expectedFileBytes)
        {
            ModelStore.TryDeleteFile(partPath);
            throw new ModelDownloadException(
                ModelDownloadErrorKind.SizeMismatch,
                modelId,
                $"Server Content-Range total length {contentRange.Length.Value} does not match expected {expectedFileBytes} bytes for model '{modelId}'.",
                expectedBytes: expectedFileBytes,
                actualBytes: contentRange.Length.Value);
        }

        if (rangeFrom != resumeOffset)
        {
            if (resumeOffset > 0 && rangeFallbackCount == 0)
            {
                return RangeDecision.RestartFromZero;
            }

            ModelStore.TryDeleteFile(partPath);
            throw new ModelDownloadException(
                ModelDownloadErrorKind.SizeMismatch,
                modelId,
                $"Server Content-Range start {rangeFrom} does not match requested offset {resumeOffset} for model '{modelId}'.",
                expectedBytes: expectedFileBytes);
        }

        // Content-Range describes the bytes actually enclosed (RFC 9110 §14.4), which may legally end before the
        // file does; the caller streams them and asks for the rest.
        long rangeLength = rangeTo - rangeFrom + 1;
        if (contentLength.HasValue && contentLength.Value != rangeLength)
        {
            if (resumeOffset > 0 && rangeFallbackCount == 0)
            {
                return RangeDecision.RestartFromZero;
            }

            ModelStore.TryDeleteFile(partPath);
            throw new ModelDownloadException(
                ModelDownloadErrorKind.SizeMismatch,
                modelId,
                $"Server partial Content-Length {contentLength.Value} does not match its Content-Range length {rangeLength} for model '{modelId}'.",
                expectedBytes: expectedFileBytes,
                actualBytes: resumeOffset + contentLength.Value);
        }

        responseEnd = rangeTo + 1;
        return RangeDecision.StreamAsRequested;
    }

    private async Task<StreamResult> StreamResponseToPartAsync(
        ModelCatalogEntry entry,
        HttpResponseMessage response,
        string partPath,
        long expectedFileBytes,
        long resumeOffset,
        long progressBaseOffset,
        bool freshStart,
        ProgressTracker progressTracker,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSizeBytes);
        using IncrementalHash? inlineHasher = freshStart ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using ITimer? readTimeoutTimer = _options.ReadTimeout != Timeout.InfiniteTimeSpan
            ? _timeProvider.CreateTimer(
                static state =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                },
                readCts,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan)
            : null;

        long currentOffset = resumeOffset;
        bool deletePartOnExit = false;

        try
        {
            await using Stream networkStream = await response.Content
                .ReadAsStreamAsync(readCts.Token)
                .ConfigureAwait(false);

            Stream openedPart;
            try
            {
                openedPart = FileOperations.OpenPartForWrite(partPath, freshStart ? 0 : resumeOffset);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw LocalFileFailure(entry, ex, "opening the partial download");
            }

            await using Stream fileStream = openedPart;

            Memory<byte> slice = buffer.AsMemory(0, CopyBufferSizeBytes);
            progressTracker.StartAttempt(progressBaseOffset + currentOffset);

            try
            {
                while (true)
                {
                    readTimeoutTimer?.Change(_options.ReadTimeout, Timeout.InfiniteTimeSpan);
                    int bytesRead = await networkStream.ReadAsync(slice, readCts.Token).ConfigureAwait(false);
                    readTimeoutTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

                    if (bytesRead == 0)
                    {
                        break;
                    }

                    if (currentOffset + bytesRead > expectedFileBytes)
                    {
                        deletePartOnExit = true;
                        throw new ModelDownloadException(
                            ModelDownloadErrorKind.SizeMismatch,
                            entry.Id,
                            $"Server sent more than the expected {expectedFileBytes} bytes for model '{entry.Id}'; partial file removed.",
                            expectedBytes: expectedFileBytes,
                            actualBytes: currentOffset + bytesRead);
                    }

                    // Write already-received bytes completely before checking cancellation so .part stays consistent.
                    try
                    {
                        await fileStream.WriteAsync(slice[..bytesRead], CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw LocalFileFailure(entry, ex, "writing the partial download");
                    }

                    inlineHasher?.AppendData(buffer.AsSpan(0, bytesRead));
                    currentOffset += bytesRead;

                    progressTracker.OnBytesWritten(progressBaseOffset + currentOffset, bytesRead);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                readTimeoutTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            byte[]? computedHash = null;
            if (inlineHasher is not null && currentOffset == expectedFileBytes)
            {
                computedHash = inlineHasher.GetHashAndReset();
            }

            return new StreamResult(currentOffset, computedHash);
        }
        finally
        {
            if (deletePartOnExit)
            {
                ModelStore.TryDeleteFile(partPath);
            }

            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private TimeSpan ComputeRetryDelay(int exponent, TimeSpan? retryAfter)
    {
        if (retryAfter.HasValue)
        {
            TimeSpan clamped = retryAfter.Value < TimeSpan.Zero ? TimeSpan.Zero : retryAfter.Value;
            return clamped > _options.MaxRetryDelay ? _options.MaxRetryDelay : clamped;
        }

        if (_options.InitialRetryDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        double factor = Math.Pow(2.0, Math.Clamp(exponent, 0, 10));
        double delayMs = Math.Min(_options.InitialRetryDelay.TotalMilliseconds * factor, _options.MaxRetryDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(delayMs);
    }

    private TimeSpan? ParseRetryAfter(RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter is null)
        {
            return null;
        }

        if (retryAfter.Delta.HasValue)
        {
            return retryAfter.Delta.Value;
        }

        if (retryAfter.Date.HasValue)
        {
            return retryAfter.Date.Value - _timeProvider.GetUtcNow();
        }

        return null;
    }

    /// <summary>Returns the <c>.part</c> length to resume from: 0 when it is missing, <paramref name="fallback"/> when unreadable or oversized.</summary>
    private static long ReadCurrentPartLength(string partPath, long fallback, long maxBytes)
    {
        try
        {
            var info = new FileInfo(partPath);
            if (!info.Exists)
            {
                return 0;
            }

            if (info.Length <= maxBytes)
            {
                return info.Length;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return fallback;
    }

    private static void EnsureHttpsUri(string modelId, Uri uri)
    {
        if (!IsStrictHttpsUri(uri))
        {
            throw new ModelDownloadException(
                ModelDownloadErrorKind.InsecureUrl,
                modelId,
                $"Only https:// URLs without user-info are permitted for model '{modelId}' (got '{SanitizeUriForMessage(uri)}').");
        }
    }

    private static bool IsStrictHttpsUri(Uri uri) =>
        uri.IsAbsoluteUri
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && uri.Host.Length > 0
        && uri.UserInfo.Length == 0;

    private static string SanitizeUriForMessage(Uri uri) =>
        uri.IsAbsoluteUri
            ? string.Create(CultureInfo.InvariantCulture, $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}")
            : uri.OriginalString;

    private static bool IsRedirectStatus(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found
        or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    private static bool IsRetryableStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)statusCode >= 500;

    private static void ReportPhase(
        IProgress<ModelDownloadProgress>? progress,
        string modelId,
        long totalBytes,
        ModelDownloadPhase phase,
        long bytesDownloaded,
        double bytesPerSecond,
        TimeSpan? eta)
    {
        progress?.Report(new ModelDownloadProgress(
            modelId,
            phase,
            bytesDownloaded,
            totalBytes,
            bytesPerSecond,
            eta));
    }

    /// <summary>
    /// One shared transfer plus its waiters. Waiter bookkeeping happens under <see cref="_inFlightGate"/>; progress
    /// sinks are a copy-on-write array, so <see cref="Report"/> reads it without locking or allocating.
    /// </summary>
    private sealed class InFlightDownload(ModelCatalogEntry entry, Lock gate) : IProgress<ModelDownloadProgress>
    {
        private readonly Lock _gate = gate;
        private IProgress<ModelDownloadProgress>[] _sinks = [];
        private ModelDownloadProgress? _completedProgress;

        public ModelCatalogEntry Entry { get; } = entry;

        /// <summary>
        /// Cancelled only when the last waiter leaves or <see cref="ModelDownloader.Dispose"/> runs. It has no timer or
        /// parent token, so it holds nothing that needs disposing, and leaving it to the GC means a late cancel can never
        /// hit a disposed source.
        /// </summary>
        public CancellationTokenSource Cancellation { get; } = new();

        public Task<string> Completion { get; set; } = null!;

        public int Waiters { get; private set; }

        public bool IsAbandoned { get; set; }

        public bool IsFinished { get; set; }

        public void AddWaiter(IProgress<ModelDownloadProgress>? sink, out ModelDownloadProgress? completedProgress)
        {
            Waiters++;
            completedProgress = _completedProgress;
            if (sink is not null && !completedProgress.HasValue)
            {
                Volatile.Write(ref _sinks, [.. _sinks, sink]);
            }
        }

        public void RemoveWaiter(IProgress<ModelDownloadProgress>? sink)
        {
            Waiters--;
            IProgress<ModelDownloadProgress>[] sinks = _sinks;
            int index = sink is null ? -1 : Array.IndexOf(sinks, sink);
            if (index < 0)
            {
                return;
            }

            var remaining = new IProgress<ModelDownloadProgress>[sinks.Length - 1];
            Array.Copy(sinks, 0, remaining, 0, index);
            Array.Copy(sinks, index + 1, remaining, index, sinks.Length - index - 1);
            Volatile.Write(ref _sinks, remaining);
        }

        public void Report(ModelDownloadProgress value)
        {
            IProgress<ModelDownloadProgress>[] sinks;
            if (value.Phase == ModelDownloadPhase.Completed)
            {
                lock (_gate)
                {
                    _completedProgress = value;
                    sinks = _sinks;
                }
            }
            else
            {
                sinks = Volatile.Read(ref _sinks);
            }

            for (int i = 0; i < sinks.Length; i++)
            {
                sinks[i].Report(value);
            }
        }
    }

    private enum RangeDecision
    {
        StreamAsRequested,
        ResetLocalOffsetAndStream,
        RestartFromZero,
    }

    private readonly record struct StreamResult(long FinalOffset, byte[]? InlineSha256);

    /// <summary>
    /// Throttled progress reporting. All intervals use monotonic <see cref="TimeProvider.GetTimestamp"/> so a wall-clock
    /// step (NTP, manual change) never freezes or floods the progress bar.
    /// </summary>
    private sealed class ProgressTracker
    {
        private readonly string _modelId;
        private readonly long _totalBytes;
        private readonly ModelDownloaderOptions _options;
        private readonly TimeProvider _timeProvider;
        private readonly IProgress<ModelDownloadProgress>? _sink;
        private long _lastSampleTimestamp;
        private long _lastReportTimestamp;
        private long _lastVerifyReportTimestamp;
        private long _verifyBaseOffset;
        private long _windowBytes;
        private bool _hasReportedDownloading;
        private bool _hasReportedVerifying;

        public ProgressTracker(
            string modelId,
            long totalBytes,
            ModelDownloaderOptions options,
            TimeProvider timeProvider,
            IProgress<ModelDownloadProgress>? sink)
        {
            _modelId = modelId;
            _totalBytes = totalBytes;
            _options = options;
            _timeProvider = timeProvider;
            _sink = sink;
            HashProgressCallback = sink is null ? null : OnBytesHashed;
        }

        public double SmoothedBytesPerSecond { get; private set; }

        /// <summary>Allocated once per download; <c>null</c> when nobody listens, so hashing pays nothing.</summary>
        public Action<long>? HashProgressCallback { get; }

        public void StartAttempt(long currentOffset)
        {
            long now = _timeProvider.GetTimestamp();
            _lastSampleTimestamp = now;
            if (!_hasReportedDownloading)
            {
                _lastReportTimestamp = now;
            }

            _windowBytes = 0;
        }

        public void BeginVerifying(long baseOffset = 0L)
        {
            if (_sink is null)
            {
                return;
            }

            _verifyBaseOffset = baseOffset;
            _hasReportedVerifying = false;
            OnBytesHashed(0);
        }

        public void OnBytesWritten(long currentOffset, int bytesAdded)
        {
            if (_sink is null)
            {
                return;
            }

            _windowBytes += bytesAdded;
            long now = _timeProvider.GetTimestamp();
            TimeSpan sinceLastReport = _timeProvider.GetElapsedTime(_lastReportTimestamp, now);
            bool isFinalByte = currentOffset >= _totalBytes;

            if (_hasReportedDownloading
                && !isFinalByte
                && sinceLastReport < _options.ProgressReportInterval)
            {
                return;
            }

            TimeSpan sampleDt = _timeProvider.GetElapsedTime(_lastSampleTimestamp, now);
            if (sampleDt > TimeSpan.Zero && _windowBytes > 0)
            {
                double instantRate = _windowBytes / sampleDt.TotalSeconds;
                if (double.IsFinite(instantRate) && instantRate > 0)
                {
                    SmoothedBytesPerSecond = SmoothedBytesPerSecond <= 0
                        ? instantRate
                        : (_options.SpeedSmoothingAlpha * instantRate) + ((1.0 - _options.SpeedSmoothingAlpha) * SmoothedBytesPerSecond);
                }

                _windowBytes = 0;
                _lastSampleTimestamp = now;
            }

            TimeSpan? eta = ComputeEta(currentOffset);
            _hasReportedDownloading = true;
            _lastReportTimestamp = now;

            _sink.Report(new ModelDownloadProgress(
                _modelId,
                ModelDownloadPhase.Downloading,
                currentOffset,
                _totalBytes,
                SmoothedBytesPerSecond,
                eta));
        }

        private void OnBytesHashed(long fileBytesHashed)
        {
            long aggregateHashed = Math.Min(_totalBytes, _verifyBaseOffset + fileBytesHashed);
            long now = _timeProvider.GetTimestamp();
            if (_hasReportedVerifying
                && aggregateHashed < _totalBytes
                && _timeProvider.GetElapsedTime(_lastVerifyReportTimestamp, now) < _options.ProgressReportInterval)
            {
                return;
            }

            _hasReportedVerifying = true;
            _lastVerifyReportTimestamp = now;
            _sink!.Report(new ModelDownloadProgress(
                _modelId,
                ModelDownloadPhase.Verifying,
                aggregateHashed,
                _totalBytes,
                0,
                null));
        }

        private TimeSpan? ComputeEta(long currentOffset)
        {
            long remaining = Math.Max(0L, _totalBytes - currentOffset);
            if (remaining == 0)
            {
                return TimeSpan.Zero;
            }

            if (SmoothedBytesPerSecond <= 0 || !double.IsFinite(SmoothedBytesPerSecond))
            {
                return null;
            }

            double seconds = remaining / SmoothedBytesPerSecond;
            if (!double.IsFinite(seconds) || seconds < 0)
            {
                return null;
            }

            if (seconds >= MaxEstimatedRemaining.TotalSeconds)
            {
                return MaxEstimatedRemaining;
            }

            return TimeSpan.FromSeconds(seconds);
        }
    }
}
