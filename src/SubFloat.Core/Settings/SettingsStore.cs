using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SubFloat.Core.Settings;

public enum SettingsLoadStatus
{
    /// <summary>The file was read at the current schema and rewritten if corrections were needed.</summary>
    Loaded,

    /// <summary>The file was absent or contained only whitespace. Defaults are returned and nothing is written.</summary>
    Missing,

    /// <summary>The file had an older schema; it was upgraded and written back.</summary>
    Migrated,

    /// <summary>A damaged file at an editable schema returned defaults and was eligible for sanitized recovery.</summary>
    Recovered,

    /// <summary>A newer or indeterminate file was preserved. Known settings are returned when available.</summary>
    ReadOnly,
}

/// <param name="Settings">Validated settings, ready to use.</param>
/// <param name="Corrections">
/// JSON paths that were changed or dropped (out of range, invalid URL, unusable list entry, unknown member).
/// Paths name members only, never their values.
/// </param>
/// <param name="Migration">Schema step taken; <c>null</c> when the file was missing or unreadable.</param>
/// <param name="BackupPath">Where the sanitized/diagnostic backup was written; <c>null</c> if skipped or unwritable.</param>
/// <param name="Error">Why the file could not be loaded normally.</param>
public sealed record SettingsLoadResult(
    AppSettings Settings,
    SettingsLoadStatus Status,
    IReadOnlyList<string> Corrections,
    SettingsMigration? Migration = null,
    string? BackupPath = null,
    Exception? Error = null)
{
    /// <summary>The file must be preserved because its schema is newer or the document could not be verified.</summary>
    public bool IsReadOnly => Status == SettingsLoadStatus.ReadOnly || Migration is { IsFromNewerVersion: true };
}

public sealed class SettingsSaveFailedEventArgs(Exception error) : EventArgs
{
    public Exception Error { get; } = error;
}

/// <summary>
/// Loads and saves <c>settings.json</c>. Every write goes to an owner-only temporary file in the same directory,
/// is flushed to disk and then renamed over the target, so a reader or a crash sees either the old or the new file,
/// never a partial one. <see cref="ScheduleSave"/> coalesces bursts of changes into one write.
/// </summary>
/// <remarks>
/// <para>
/// Only the typed schema is ever written (see <see cref="SettingsJson"/>). A file of the current or an older schema that
/// needed any correction on load (migration, unknown member, invalid URL, dropped entry, out-of-range value) is rewritten
/// at once, so nothing that was discarded stays on disk. Files with a newer schema or that cannot be verified are
/// read-only. A save over one fails with <see cref="SettingsReadOnlyException"/>.
/// </para>
/// <para>
/// Every load-modify-write and every save holds an exclusive lock on <c>settings.json.lock</c>, so separate stores (and
/// separate processes) on the same file cannot interleave. The lock file is created once and never deleted: on Unix,
/// unlinking a lock file another store has open would let a third one lock a different inode.
/// </para>
/// </remarks>
public sealed class SettingsStore : IDisposable
{
    /// <summary>Maximum file size for binding on load or writing on save.</summary>
    public const int MaxFileBytes = 1 << 20;

    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Default for how long a load or save waits for another store holding <see cref="LockPath"/> before failing with an
    /// <see cref="IOException"/>. A failed <see cref="Save"/> waits once: it is not kept pending, so dispose does not wait again.
    /// </summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    // Larger files cannot be verified within the version scan budget.
    private const int MaxVersionScanBytes = 64 << 20;
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // Windows refuses to replace a file while another process (indexer, antivirus, a reader) holds it open,
    // so the rename is retried briefly before the error surfaces.
    private static readonly int[] RetryDelaysMs = [10, 25, 50, 100];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding Utf16Le = new(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding Utf16Be = new(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);

    private static readonly UTF32Encoding Utf32Le = new(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
    private static readonly UTF32Encoding Utf32Be = new(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);

    // A replacement must never supply a missing structural character or complete a version key or value.
    private static readonly DecoderFallback ScanFallback = new DecoderReplacementFallback("\uFFFD");

    private readonly TimeSpan _debounce;
    private readonly TimeProvider _time;
    private readonly SettingsMigrator _migrator;
    private readonly TimeSpan _lockTimeout;
    private readonly Lock _pendingGate = new();
    private readonly Lock _writeGate = new();
    private string? _pending;
    private ITimer? _timer;
    private long _writeGeneration;
    private bool _disposed;

    /// <param name="filePath">The settings file.</param>
    /// <param name="debounce">Quiet interval before a scheduled save is written; default <see cref="DefaultDebounce"/>.</param>
    /// <param name="timeProvider">Clock for the debounce timer and backup stamps.</param>
    /// <param name="migrator">Schema migrations; default <see cref="SettingsMigrator.Default"/>.</param>
    /// <param name="lockTimeout">How long to wait for another store holding <see cref="LockPath"/>; default <see cref="LockTimeout"/>.</param>
    public SettingsStore(
        string filePath,
        TimeSpan? debounce = null,
        TimeProvider? timeProvider = null,
        SettingsMigrator? migrator = null,
        TimeSpan? lockTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
        _debounce = debounce ?? DefaultDebounce;
        ArgumentOutOfRangeException.ThrowIfLessThan(_debounce, TimeSpan.Zero, nameof(debounce));
        _time = timeProvider ?? TimeProvider.System;
        _migrator = migrator ?? SettingsMigrator.Default;
        _lockTimeout = lockTimeout ?? LockTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThan(_lockTimeout, TimeSpan.Zero, nameof(lockTimeout));
    }

    /// <summary>
    /// A save not called directly (scheduled, on dispose, or the write-back in <see cref="Load"/>) failed. After an I/O
    /// failure the data stays pending; a write-back too large for <see cref="MaxFileBytes"/>, or a save refused with
    /// <see cref="SettingsReadOnlyException"/>, is reported once and dropped.
    /// </summary>
    public event EventHandler<SettingsSaveFailedEventArgs>? SaveFailed;

    public string FilePath { get; }

    public string BackupPath => FilePath + ".bad";

    /// <summary>Exclusive lock shared by every store on <see cref="FilePath"/>. Created on first use, never deleted.</summary>
    public string LockPath => FilePath + ".lock";

    public bool HasPendingSave
    {
        get
        {
            lock (_pendingGate)
            {
                return _pending is not null;
            }
        }
    }

    private string DirectoryPath => Path.GetDirectoryName(FilePath)!;

    /// <summary>
    /// Reads, migrates and validates the file. A file that cannot be verified is left in place and reported read-only.
    /// Transient I/O errors or a lock timeout propagate.
    /// A missing file writes nothing, not even the lock file.
    /// </summary>
    public SettingsLoadResult Load()
    {
        var failures = new List<Exception>();
        SettingsLoadResult result;
        lock (_writeGate)
        {
            result = LoadUnderFileLock(failures);
        }

        Report(failures);
        return result;
    }

    /// <summary>
    /// Writes <paramref name="settings"/> now, replacing any pending scheduled save. A failure is thrown here and is not
    /// kept pending, so neither <see cref="Flush"/> nor <see cref="Dispose"/> retries it (or waits for the lock again).
    /// </summary>
    /// <exception cref="ArgumentException">A URL field is not an allowed URL (see <see cref="SettingsUrl"/>); nothing changes.</exception>
    /// <exception cref="InvalidOperationException">The document exceeds <see cref="MaxFileBytes"/>; nothing changes.</exception>
    /// <exception cref="SettingsReadOnlyException">The existing file has a newer schema or could not be verified.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be replaced.</exception>
    /// <exception cref="IOException">Another store held the lock past the lock timeout, or the write failed.</exception>
    public void Save(AppSettings settings)
    {
        string json = PrepareSnapshot(settings);
        lock (_writeGate)
        {
            lock (_pendingGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _pending = null;
            }

            WriteLocked(json);
        }
    }

    /// <summary>
    /// Takes a snapshot of <paramref name="settings"/> now and writes it once no further call arrives for the debounce
    /// interval. Call it after every change; later edits to the object are not seen until the next call.
    /// </summary>
    /// <exception cref="ArgumentException">A URL field is not an allowed URL (see <see cref="SettingsUrl"/>); nothing changes.</exception>
    /// <exception cref="InvalidOperationException">The document exceeds <see cref="MaxFileBytes"/>; nothing changes.</exception>
    public void ScheduleSave(AppSettings settings)
    {
        string json = PrepareSnapshot(settings);
        lock (_pendingGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pending = json;
            _timer ??= _time.CreateTimer(
                static state => ((SettingsStore)state!).FlushInBackground(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Writes the pending snapshot, if any, and the error propagates on failure. After an I/O failure the snapshot stays
    /// pending for a later retry; one refused with <see cref="SettingsReadOnlyException"/> is dropped, since retrying
    /// cannot succeed while the newer file is there.
    /// </summary>
    public void Flush()
    {
        lock (_writeGate)
        {
            string? json;
            lock (_pendingGate)
            {
                json = _pending;
                _pending = null;
            }

            if (json is null)
            {
                return;
            }

            try
            {
                WriteLocked(json);
            }
            catch (Exception error) when (error is not SettingsReadOnlyException)
            {
                lock (_pendingGate)
                {
                    // A snapshot scheduled meanwhile is newer: keep that one.
                    _pending ??= json;
                }

                throw;
            }
        }
    }

    /// <summary>Stops the debounce timer and writes a pending save; a failure is reported through <see cref="SaveFailed"/>.</summary>
    public void Dispose()
    {
        lock (_pendingGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }

        FlushInBackground();
    }

    // Indented when it fits, compact otherwise: a compact file near the limit (e.g. an old prototype file) must still
    // be writable after migration instead of failing because indentation alone pushed it over.
    private static string PrepareSnapshot(AppSettings settings)
    {
        string json = SettingsJson.Serialize(settings, indented: true);
        if (Utf8NoBom.GetByteCount(json) <= MaxFileBytes)
        {
            return json;
        }

        json = SettingsJson.Serialize(settings, indented: false);
        int byteCount = Utf8NoBom.GetByteCount(json);
        if (byteCount > MaxFileBytes)
        {
            throw new InvalidOperationException($"Settings document is {byteCount} bytes, exceeding the {MaxFileBytes}-byte limit.");
        }

        return json;
    }

    // Caller holds _writeGate.
    private void WriteLocked(string json)
    {
        using FileStream? fileLock = AcquireFileLock(createDirectory: true, createLockFile: true, out _);
        DiskFile file = ReadDiskFile(buildRoot: false);
        if (file.Error is UnauthorizedAccessException denied && Directory.Exists(FilePath))
        {
            // A directory blocking the destination is an I/O failure. Scheduled writes can retry after it is removed.
            throw DirectoryOccupiesFilePath(denied);
        }

        if (file.Version > _migrator.CurrentVersion || (file.Version is null && file.Error is not null))
        {
            throw new SettingsReadOnlyException(file.Version, _migrator.CurrentVersion, file.Error);
        }

        WriteAtomicTo(FilePath, json);
        _writeGeneration++;
    }

    // Caller holds _writeGate. Only a load that finds a file takes the lock and so may create the lock file; an existing
    // lock file is always taken, since another store may be creating the settings file right now.
    private SettingsLoadResult LoadUnderFileLock(List<Exception> failures)
    {
        if (Directory.Exists(FilePath))
        {
            // Same result whether or not a save has already created the lock file.
            return ReadOnlyResult(new AppSettings(), version: null, DirectoryOccupiesFilePath());
        }

        bool createLockFile = File.Exists(FilePath);
        while (true)
        {
            using (FileStream? fileLock = AcquireFileLock(createDirectory: false, createLockFile, out bool lockFileMissing))
            {
                if (!lockFileMissing)
                {
                    return LoadLocked(failures);
                }
            }

            // Neither the file nor its lock file existed. A store writes the file only while holding the lock, so if the
            // file is still missing there is nothing to load; if it appeared meanwhile, load it under the lock after all.
            if (!File.Exists(FilePath))
            {
                return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Missing, []);
            }

            createLockFile = true;
        }
    }

    // Caller holds _writeGate and the file lock.
    private SettingsLoadResult LoadLocked(List<Exception> failures)
    {
        long readGeneration = _writeGeneration;
        DiskFile file = ReadDiskFile(buildRoot: true);
        if (file.Version > _migrator.CurrentVersion)
        {
            AppSettings newer = file.Root is { } newerRoot ? SettingsJson.BindTolerant(newerRoot) : new AppSettings();
            return ReadOnlyResult(newer, file.Version, file.Error);
        }

        if (file.Version is null)
        {
            return file.Error is { } error
                ? ReadOnlyResult(new AppSettings(), version: null, error)
                : new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Missing, []);
        }

        if (file.Error is SettingsFormatException damage)
        {
            return Recover(damage, file.Root, file.Length, readGeneration, failures);
        }

        JsonObject root = file.Root!;
        AppSettings settings;
        SettingsMigration migration;
        List<string> corrections;
        try
        {
            migration = _migrator.Migrate(root);
            settings = SettingsJson.Bind(root);
            corrections = SettingsJson.FindUnknownMembers(root, settings);
        }
        catch (Exception exception) when (SettingsJson.IsContentError(exception))
        {
            var bindingError = exception as SettingsFormatException
                ?? new SettingsFormatException("Settings file could not be read.", exception);
            return Recover(bindingError, root, file.Length, readGeneration, failures);
        }

        if (file.PlacementsNormalized)
        {
            corrections.Add("overlay.placements");
        }

        corrections.AddRange(SettingsValidator.Validate(settings));
        if (migration.Changed || corrections.Count > 0)
        {
            // Rewrite the clean allowlist document so nothing that was dropped or cleared (an unknown member, a
            // credential-bearing URL, a discarded list entry) stays on disk.
            WriteBack(settings, readGeneration, failures);
        }

        SettingsLoadStatus status = migration.Changed ? SettingsLoadStatus.Migrated : SettingsLoadStatus.Loaded;
        return new SettingsLoadResult(settings, status, corrections, migration);
    }

    private static SettingsLoadResult ReadOnlyResult(AppSettings settings, int? version, Exception? error)
    {
        if (version is int newer)
        {
            var migration = new SettingsMigration(newer, newer, IsFromNewerVersion: true);
            return new SettingsLoadResult(settings, SettingsLoadStatus.ReadOnly, SettingsValidator.Validate(settings), migration, Error: error);
        }

        return new SettingsLoadResult(settings, SettingsLoadStatus.ReadOnly, [], Error: error);
    }

    private static IOException DirectoryOccupiesFilePath(Exception? inner = null) =>
        new("A directory occupies the settings file path.", inner);

    private static SettingsFormatException OversizedFileError() =>
        new($"Settings file is larger than {MaxFileBytes} bytes.");

    // Caller holds _writeGate and the file lock. Skipped when a save from this store is pending: that one is newer.
    private void WriteBack(AppSettings settings, long readGeneration, List<Exception> failures)
    {
        lock (_pendingGate)
        {
            if (_disposed || _pending is not null || _writeGeneration != readGeneration)
            {
                return;
            }
        }

        string json;
        try
        {
            json = PrepareSnapshot(settings);
        }
        catch (InvalidOperationException error)
        {
            failures.Add(error);
            return;
        }

        try
        {
            WriteAtomicTo(FilePath, json);
            _writeGeneration++;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lock (_pendingGate)
            {
                _pending ??= json;
            }

            failures.Add(error);
        }
    }

    // Caller holds _writeGate and the file lock.
    private SettingsLoadResult Recover(SettingsFormatException error, JsonObject? root, long rawLength, long readGeneration, List<Exception> failures)
    {
        var defaults = new AppSettings();
        lock (_pendingGate)
        {
            if (_disposed || _pending is not null || _writeGeneration != readGeneration)
            {
                // A newer save from this store is waiting to replace the file; leave the file to it.
                return new SettingsLoadResult(defaults, SettingsLoadStatus.Recovered, [], null, null, error);
            }
        }

        string defaultsJson = PrepareSnapshot(defaults);
        string backupContent = BuildBackup(root, rawLength, error);
        string? backup = BackupPath;
        try
        {
            // Never more permissive than the file it was salvaged from.
            WriteAtomicTo(BackupPath, backupContent, capModeFrom: FilePath);
        }
        catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
        {
            // Keep the unreadable file where it is rather than overwrite the only copy.
            backup = null;
        }

        if (backup is not null)
        {
            try
            {
                WriteAtomicTo(FilePath, defaultsJson);
                _writeGeneration++;
            }
            catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException)
            {
                lock (_pendingGate)
                {
                    _pending ??= defaultsJson;
                }

                failures.Add(writeError);
            }
        }

        return new SettingsLoadResult(defaults, SettingsLoadStatus.Recovered, [], null, backup, error);
    }

    // The backup never holds raw bytes of the damaged file: either the settings that could be salvaged from it, bound
    // to the typed schema and validated (so it is itself a loadable settings file), or a stub of safe metadata.
    private string BuildBackup(JsonObject? root, long rawLength, SettingsFormatException error)
    {
        if (root is not null)
        {
            try
            {
                AppSettings salvaged = SettingsJson.BindTolerant(root);
                SettingsValidator.Validate(salvaged);
                return PrepareSnapshot(salvaged);
            }
            catch (Exception salvageError) when (SettingsJson.IsContentError(salvageError))
            {
            }
        }

        // error.Message is always one of this assembly's fixed messages, never text taken from the file.
        var diagnostic = new JsonObject
        {
            ["recoveredAt"] = _time.GetUtcNow().ToString("O"),
            ["reason"] = error.Message,
            ["originalBytes"] = rawLength,
            ["note"] = "The original settings file could not be read; its content was not copied here.",
        };
        return diagnostic.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
    }

    private void FlushInBackground()
    {
        try
        {
            Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SaveFailed?.Invoke(this, new SettingsSaveFailedEventArgs(error));
        }
    }

    // Raised only after every lock is released, so a handler may call Save or Load.
    private void Report(List<Exception> failures)
    {
        foreach (Exception failure in failures)
        {
            SaveFailed?.Invoke(this, new SettingsSaveFailedEventArgs(failure));
        }
    }

    /// <summary>
    /// Takes the cross-store lock. Returns <c>null</c> when the lock file cannot be created or opened at all (for
    /// example a read-only directory): then nothing can be written either, and every write reports its own error.
    /// With <paramref name="createLockFile"/> <c>false</c>, an absent lock file is not created: the result is <c>null</c>
    /// and <paramref name="lockFileMissing"/> is set.
    /// </summary>
    /// <exception cref="IOException">Another store held the lock for longer than the lock timeout.</exception>
    private FileStream? AcquireFileLock(bool createDirectory, bool createLockFile, out bool lockFileMissing)
    {
        lockFileMissing = false;
        if (createDirectory)
        {
            Directory.CreateDirectory(DirectoryPath);
        }

        var options = new FileStreamOptions
        {
            Mode = createLockFile ? FileMode.OpenOrCreate : FileMode.Open,
            Access = FileAccess.Read,
            // FileShare.None is an exclusive flock(2) on Unix and a sharing-mode lock on Windows: a second store,
            // in this process or another, cannot open the file until this handle is disposed.
            Share = FileShare.None,
        };
        if (createLockFile && !OperatingSystem.IsWindows())
        {
            // Only valid for a mode that can create the file.
            options.UnixCreateMode = OwnerReadWrite;
        }

        long started = Environment.TickCount64;
        int delayMs = 1;
        while (true)
        {
            try
            {
                return new FileStream(LockPath, options);
            }
            catch (Exception error) when (!createLockFile && error is FileNotFoundException or DirectoryNotFoundException)
            {
                lockFileMissing = true;
                return null;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException error)
            {
                if (Environment.TickCount64 - started >= (long)_lockTimeout.TotalMilliseconds)
                {
                    throw new IOException($"Timed out waiting for the settings lock {LockPath}.", error);
                }

                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs * 2, 50);
            }
        }
    }

    private DiskFile ReadDiskFile(bool buildRoot)
    {
        DiskFile file = default;
        try
        {
            WithRetry(() =>
            {
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                file = InspectDiskFile(stream, buildRoot);
            });
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }
        catch (UnauthorizedAccessException error)
        {
            file = new DiskFile(0, Error: error);
        }

        return file;
    }

    private DiskFile InspectDiskFile(FileStream stream, bool buildRoot)
    {
        long length = stream.Length;
        if (length > MaxVersionScanBytes)
        {
            return new DiskFile(length, Error: new SettingsFormatException("Settings file exceeds the schema scan limit."));
        }

        Span<byte> header = stackalloc byte[(int)Math.Min(length, 4)];
        stream.ReadExactly(header);
        (Encoding encoding, int bomLength) = DetectEncoding(header);
        stream.Position = bomLength;
        bool canBind = encoding is not UTF32Encoding;

        return length <= MaxFileBytes
            ? InspectSmallFile(stream, length, encoding, bomLength, canBind, buildRoot)
            : InspectOversizedFile(stream, length, encoding, bomLength, canBind);
    }

    private DiskFile InspectSmallFile(FileStream stream, long length, Encoding encoding, int bomLength, bool canBind, bool buildRoot)
    {
        var bytes = GC.AllocateUninitializedArray<byte>((int)length - bomLength);
        stream.ReadExactly(bytes);
        SettingsTextReader.RequireEndOfFile(stream);

        string text;
        SettingsFormatException error;
        try
        {
            text = encoding.GetString(bytes);
        }
        catch (DecoderFallbackException invalidEncoding)
        {
            text = ScanEncoding(encoding).GetString(bytes);
            error = new SettingsFormatException("Settings file encoding is invalid.", invalidEncoding);
            return ScanDamagedText(text, length, canBind, error);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        if (!canBind)
        {
            error = new SettingsFormatException("Settings file encoding is unsupported for editing.");
            return ScanDamagedText(text, length, canBind, error);
        }

        try
        {
            (JsonObject? root, int? version, bool placementsNormalized) = SettingsJson.ParseDocument(text, buildRoot);
            if (version.HasValue)
            {
                return new DiskFile(length, version, root, PlacementsNormalized: placementsNormalized);
            }

            error = new SettingsFormatException("Settings schemaVersion is not a non-negative integer.");
        }
        catch (SettingsFormatException invalidJson)
        {
            error = invalidJson;
        }

        return ScanDamagedText(text, length, canBind, error);
    }

    private DiskFile ScanDamagedText(string text, long length, bool canBind, SettingsFormatException error)
    {
        var scanner = new SchemaVersionScanner();
        scanner.Append(text);
        return new DiskFile(length, VerifiedVersion(scanner, canBind), Error: error);
    }

    private DiskFile InspectOversizedFile(FileStream stream, long length, Encoding encoding, int bomLength, bool canBind)
    {
        long bodyLength = length - bomLength;
        var scanner = new SchemaVersionScanner();
        using (var reader = new SettingsTextReader(stream, ScanEncoding(encoding), bodyLength))
        {
            ReadOnlySpan<char> chunk;
            while (!(chunk = reader.ReadChunk()).IsEmpty)
            {
                scanner.Append(chunk);
            }
        }

        if (scanner.IsWhitespaceOnly)
        {
            return default;
        }

        int? version = VerifiedVersion(scanner, canBind);
        if (!version.HasValue && canBind && scanner.HighestVersion < 0 && !scanner.IsAmbiguous)
        {
            // Only a verified JSON object can supply an implicit legacy schema. Walk it with strict decoding
            // and bounded state so a single large value cannot expand to a complete in-memory document.
            stream.Position = bomLength;
            try
            {
                using var reader = new SettingsTextReader(stream, encoding, bodyLength);
                if (new LegacySettingsVerifier(reader).IsVersionlessObject())
                {
                    version = 0;
                }
            }
            catch (Exception error) when (error is DecoderFallbackException or SettingsFormatException)
            {
                // The scan did not establish an editable schema. Keep the original bytes.
            }
        }

        return new DiskFile(length, version, Error: OversizedFileError());
    }

    private int? VerifiedVersion(SchemaVersionScanner scanner, bool canBind)
    {
        int version = scanner.HighestVersion;
        return version > _migrator.CurrentVersion || (version >= 0 && canBind && !scanner.IsAmbiguous) ? version : null;
    }

    private static Encoding ScanEncoding(Encoding encoding) =>
        Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, ScanFallback);

    private static (Encoding Encoding, int BomLength) DetectEncoding(ReadOnlySpan<byte> header)
    {
        // Prefer the complete four-byte BOM over the UTF-16 LE BOM it can start with.
        if (header.StartsWith(Utf32Le.Preamble))
        {
            return (Utf32Le, Utf32Le.Preamble.Length);
        }

        if (header.StartsWith(Utf32Be.Preamble))
        {
            return (Utf32Be, Utf32Be.Preamble.Length);
        }

        if (header.StartsWith(Utf16Le.Preamble))
        {
            return (Utf16Le, Utf16Le.Preamble.Length);
        }

        if (header.StartsWith(Utf16Be.Preamble))
        {
            return (Utf16Be, Utf16Be.Preamble.Length);
        }

        ReadOnlySpan<byte> utf8Bom = [0xEF, 0xBB, 0xBF];
        return (Utf8NoBom, header.StartsWith(utf8Bom) ? utf8Bom.Length : 0);
    }

    private static void WriteAtomicTo(string targetPath, string content, string? capModeFrom = null)
    {
        string directory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(directory);

        // Same directory as the target: a rename within one volume is what makes the replace atomic.
        string temporary = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.WriteThrough,
            };
            if (!OperatingSystem.IsWindows())
            {
                // Owner-only (0600) from creation, and never wider than the file being replaced (0400 stays 0400,
                // 0000 stays 0000) or, for a backup, than the file it was taken from.
                UnixFileMode mode = CapMode(OwnerReadWrite, targetPath);
                if (capModeFrom is not null)
                {
                    mode = CapMode(mode, capModeFrom);
                }

                options.UnixCreateMode = mode;
            }

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(Utf8NoBom.GetBytes(content));
                stream.Flush(flushToDisk: true);
            }

            // rename(2) on Unix; MoveFileEx(MOVEFILE_REPLACE_EXISTING) on Windows. Both replace the directory entry
            // in one step on the same volume, so the target always holds a complete file.
            WithRetry(() => File.Move(temporary, targetPath, overwrite: true));
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static UnixFileMode CapMode(UnixFileMode mode, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return mode;
        }

        try
        {
            return File.Exists(path) ? mode & File.GetUnixFileMode(path) : mode;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return mode;
        }
    }

    private static void WithRetry(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception error) when (attempt < RetryDelaysMs.Length && IsTransient(error))
            {
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
        }
    }

    private static bool IsTransient(Exception error) =>
        error is UnauthorizedAccessException || (error is IOException && error is not FileNotFoundException and not DirectoryNotFoundException);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private readonly record struct DiskFile(
        long Length,
        int? Version = null,
        JsonObject? Root = null,
        Exception? Error = null,
        bool PlacementsNormalized = false);
}
