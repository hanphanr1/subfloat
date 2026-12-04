using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SubFloat.Core.Settings;

public enum SettingsLoadStatus
{
    /// <summary>
    /// The file was read at the current schema (and rewritten if anything had to be corrected), or at a newer schema,
    /// in which case it is read-only (<see cref="SettingsLoadResult.IsReadOnly"/>) and never written.
    /// </summary>
    Loaded,

    /// <summary>No file yet; defaults are returned and nothing is written.</summary>
    Missing,

    /// <summary>The file had an older schema; it was upgraded and written back.</summary>
    Migrated,

    /// <summary>
    /// The file was unreadable; a backup holding only the salvaged, validated settings (or a diagnostic stub with no file
    /// content) was written to <c>.bad</c> and defaults were written.
    /// </summary>
    Recovered,
}

/// <param name="Settings">Validated settings, ready to use.</param>
/// <param name="Corrections">
/// JSON paths that were changed or dropped (out of range, invalid URL, unusable list entry, unknown member).
/// Paths name members only, never their values.
/// </param>
/// <param name="Migration">Schema step taken; <c>null</c> when the file was missing or unreadable.</param>
/// <param name="BackupPath">Where the sanitized/diagnostic backup was written; <c>null</c> if skipped or unwritable.</param>
/// <param name="Error">Why the file was unreadable (also set for a damaged file of a newer schema, which is left alone).</param>
public sealed record SettingsLoadResult(
    AppSettings Settings,
    SettingsLoadStatus Status,
    IReadOnlyList<string> Corrections,
    SettingsMigration? Migration = null,
    string? BackupPath = null,
    Exception? Error = null)
{
    /// <summary>The file was written by a newer build: this build read what it understands and will not write the file.</summary>
    public bool IsReadOnly => Migration is { IsFromNewerVersion: true };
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
/// at once, so nothing that was discarded stays on disk. A file of a newer schema is read-only: it is never rewritten,
/// recovered or overwritten, and a save over it fails with <see cref="SettingsReadOnlyException"/>.
/// </para>
/// <para>
/// Every load-modify-write and every save holds an exclusive lock on <c>settings.json.lock</c>, so separate stores (and
/// separate processes) on the same file cannot interleave. The lock file is created once and never deleted: on Unix,
/// unlinking a lock file another store has open would let a third one lock a different inode.
/// </para>
/// </remarks>
public sealed class SettingsStore : IDisposable
{
    /// <summary>Larger files are not settings this app wrote and are treated as corrupt or rejected on save.</summary>
    public const int MaxFileBytes = 1 << 20;

    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a load or save waits for another store holding <see cref="LockPath"/> before failing with an <see cref="IOException"/>.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // Enough to find a root-level schemaVersion in an oversized file without reading all of it.
    private const int VersionProbeBytes = 64 * 1024;

    // Windows refuses to replace a file while another process (indexer, antivirus, a reader) holds it open,
    // so the rename is retried briefly before the error surfaces.
    private static readonly int[] RetryDelaysMs = [10, 25, 50, 100];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly TimeSpan _debounce;
    private readonly TimeProvider _time;
    private readonly SettingsMigrator _migrator;
    private readonly Lock _pendingGate = new();
    private readonly Lock _writeGate = new();
    private string? _pending;
    private ITimer? _timer;
    private long _writeGeneration;
    private bool _disposed;

    public SettingsStore(string filePath, TimeSpan? debounce = null, TimeProvider? timeProvider = null, SettingsMigrator? migrator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
        _debounce = debounce ?? DefaultDebounce;
        ArgumentOutOfRangeException.ThrowIfLessThan(_debounce, TimeSpan.Zero, nameof(debounce));
        _time = timeProvider ?? TimeProvider.System;
        _migrator = migrator ?? SettingsMigrator.Default;
    }

    /// <summary>
    /// A save not called directly (scheduled, on dispose, or the write-back in <see cref="Load"/>) failed. After an I/O
    /// failure the data stays pending; a write-back too large for <see cref="MaxFileBytes"/> is reported and dropped.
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
    /// Reads, migrates and validates the file. Bad content never fails the load and never throws; an I/O error while
    /// reading (other than "not found"), or another store holding the lock past <see cref="LockTimeout"/>, propagates.
    /// </summary>
    public SettingsLoadResult Load()
    {
        var failures = new List<Exception>();
        SettingsLoadResult result;
        lock (_writeGate)
        {
            // No directory means no file: report Missing without creating anything.
            using FileStream? fileLock = Directory.Exists(DirectoryPath) ? AcquireFileLock(createDirectory: false) : null;
            result = LoadLocked(failures);
        }

        Report(failures);
        return result;
    }

    /// <summary>Writes <paramref name="settings"/> now, replacing any pending scheduled save.</summary>
    /// <exception cref="ArgumentException">A URL field is not an allowed URL (see <see cref="SettingsUrl"/>); nothing changes.</exception>
    /// <exception cref="InvalidOperationException">The document exceeds <see cref="MaxFileBytes"/>; nothing changes.</exception>
    /// <exception cref="SettingsReadOnlyException">The file on disk has a newer schema; the save stays pending.</exception>
    public void Save(AppSettings settings)
    {
        string json = PrepareSnapshot(settings);
        lock (_pendingGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pending = json;
        }

        Flush();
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

    /// <summary>Writes the pending snapshot, if any. On failure it stays pending and the error propagates.</summary>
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
                using FileStream? fileLock = AcquireFileLock(createDirectory: true);
                if (TryReadNewerVersionOnDisk(out int fileVersion))
                {
                    throw new SettingsReadOnlyException(fileVersion, _migrator.CurrentVersion);
                }

                WriteAtomicTo(FilePath, json);
                _writeGeneration++;
            }
            catch
            {
                lock (_pendingGate)
                {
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

    // Caller holds _writeGate and the file lock.
    private SettingsLoadResult LoadLocked(List<Exception> failures)
    {
        long readGeneration = _writeGeneration;
        RawFile raw = ReadRaw();

        if (raw.Oversized)
        {
            var tooLarge = new SettingsFormatException($"Settings file is larger than {MaxFileBytes} bytes.");
            return IsNewerVersion(raw.Prefix, isFinalBlock: false, out int newerVersion)
                ? ReadOnlyResult(new AppSettings(), newerVersion, tooLarge)
                : Recover(tooLarge, root: null, raw.Length, readGeneration, failures);
        }

        if (raw.Text is null)
        {
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Missing, []);
        }

        JsonObject? root = null;
        AppSettings settings;
        SettingsMigration migration;
        List<string> corrections;
        try
        {
            root = SettingsJson.Parse(raw.Text);
            migration = _migrator.Migrate(root);
            if (migration.IsFromNewerVersion)
            {
                // Read-only: bind what this build understands, default the rest, and never touch the file.
                AppSettings newer = SettingsJson.BindTolerant(root);
                return new SettingsLoadResult(newer, SettingsLoadStatus.Loaded, SettingsValidator.Validate(newer), migration);
            }

            settings = SettingsJson.Bind(root);
            corrections = SettingsJson.FindUnknownMembers(root, settings);
        }
        catch (Exception exception) when (SettingsJson.IsContentError(exception))
        {
            var error = exception as SettingsFormatException
                ?? new SettingsFormatException("Settings file could not be read.", exception);
            if (IsNewerVersion(Utf8NoBom.GetBytes(raw.Text), isFinalBlock: true, out int newerVersion))
            {
                // Damaged, but written by a newer build: still never recovered or overwritten.
                return ReadOnlyResult(root is null ? new AppSettings() : SettingsJson.BindTolerant(root), newerVersion, error);
            }

            return Recover(error, root, raw.Length, readGeneration, failures);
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

    private static SettingsLoadResult ReadOnlyResult(AppSettings settings, int fileVersion, Exception error) =>
        new(settings, SettingsLoadStatus.Loaded, SettingsValidator.Validate(settings), new SettingsMigration(fileVersion, fileVersion, true), null, error);

    private bool IsNewerVersion(ReadOnlySpan<byte> utf8, bool isFinalBlock, out int version) =>
        SettingsJson.TryReadSchemaVersion(utf8, isFinalBlock, out version) && version > _migrator.CurrentVersion;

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
    /// </summary>
    /// <exception cref="IOException">Another store held the lock for longer than <see cref="LockTimeout"/>.</exception>
    private FileStream? AcquireFileLock(bool createDirectory)
    {
        if (createDirectory)
        {
            Directory.CreateDirectory(DirectoryPath);
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Read,
            // FileShare.None is an exclusive flock(2) on Unix and a sharing-mode lock on Windows: a second store,
            // in this process or another, cannot open the file until this handle is disposed.
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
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
            catch (Exception error) when (error is UnauthorizedAccessException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException error)
            {
                if (Environment.TickCount64 - started >= (long)LockTimeout.TotalMilliseconds)
                {
                    throw new IOException($"Timed out waiting for the settings lock {LockPath}.", error);
                }

                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs * 2, 50);
            }
        }
    }

    private bool TryReadNewerVersionOnDisk(out int version)
    {
        version = -1;
        try
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bool complete = stream.Length <= MaxFileBytes;
            byte[] buffer = new byte[complete ? (int)stream.Length : VersionProbeBytes];
            int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return IsNewerVersion(buffer.AsSpan(0, read), complete, out version);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Missing or unreadable: nothing on disk that this save could downgrade.
            return false;
        }
    }

    private RawFile ReadRaw()
    {
        RawFile raw = default;
        try
        {
            WithRetry(() =>
            {
                // Share Delete so a concurrent save can rename over the file while it is being read.
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long length = stream.Length;
                if (length > MaxFileBytes)
                {
                    byte[] prefix = new byte[VersionProbeBytes];
                    int read = stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
                    raw = new RawFile(null, length, true, prefix[..read]);
                    return;
                }

                using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                raw = new RawFile(reader.ReadToEnd(), length, false, []);
            });
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }

        return raw;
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

    /// <param name="Text">Decoded content; <c>null</c> when missing or oversized.</param>
    /// <param name="Length">Size in bytes.</param>
    /// <param name="Oversized">Larger than <see cref="MaxFileBytes"/>; only <paramref name="Prefix"/> was read.</param>
    /// <param name="Prefix">First bytes of an oversized file, for finding its schema version.</param>
    private readonly record struct RawFile(string? Text, long Length, bool Oversized, byte[] Prefix);
}
