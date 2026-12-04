using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SubFloat.Core.Settings;

public enum SettingsLoadStatus
{
    /// <summary>The file was read at the current (or a newer) schema.</summary>
    Loaded,

    /// <summary>No file yet; defaults are returned and nothing is written.</summary>
    Missing,

    /// <summary>The file had an older schema; it was upgraded and written back.</summary>
    Migrated,

    /// <summary>The file was unreadable; a sanitized or diagnostic backup was written to <c>.bad</c> and defaults were written.</summary>
    Recovered,
}

/// <param name="Settings">Validated settings, ready to use.</param>
/// <param name="Corrections">JSON paths the validator changed (out of range, unknown, missing).</param>
/// <param name="Migration">Schema step taken; <c>null</c> when the file was missing or unreadable.</param>
/// <param name="BackupPath">Where the sanitized/diagnostic backup was written; <c>null</c> if skipped or unwritable.</param>
/// <param name="Error">Why the file was unreadable.</param>
public sealed record SettingsLoadResult(
    AppSettings Settings,
    SettingsLoadStatus Status,
    IReadOnlyList<string> Corrections,
    SettingsMigration? Migration = null,
    string? BackupPath = null,
    Exception? Error = null);

public sealed class SettingsSaveFailedEventArgs(Exception error) : EventArgs
{
    public Exception Error { get; } = error;
}

/// <summary>
/// Loads and saves <c>settings.json</c>. Every write goes to an owner-only temporary file in the same directory,
/// is flushed to disk and then renamed over the target, so a reader or a crash sees either the old or the new file,
/// never a partial one. <see cref="ScheduleSave"/> coalesces bursts of changes into one write.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    /// <summary>Larger files are not settings this app wrote and are treated as corrupt or rejected on save.</summary>
    public const int MaxFileBytes = 1 << 20;

    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);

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

    /// <summary>A save not called directly (scheduled, on dispose, or the write-back in <see cref="Load"/>) failed; the data stays pending.</summary>
    public event EventHandler<SettingsSaveFailedEventArgs>? SaveFailed;

    public string FilePath { get; }

    public string BackupPath => FilePath + ".bad";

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

    /// <summary>
    /// Reads, migrates and validates the file. Bad content never fails the load; an I/O error while reading
    /// (other than "not found") propagates.
    /// </summary>
    public SettingsLoadResult Load()
    {
        string? text;
        long fileLength;
        long readGeneration;
        bool oversized;

        lock (_writeGate)
        {
            readGeneration = _writeGeneration;
            (text, fileLength, oversized) = ReadRaw();
        }

        if (oversized)
        {
            return Recover(
                new SettingsFormatException($"Settings file is larger than {MaxFileBytes} bytes."),
                rawText: null,
                rawLength: fileLength,
                readGeneration);
        }

        if (text is null)
        {
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Missing, []);
        }

        AppSettings settings;
        SettingsMigration migration;
        try
        {
            var root = SettingsJson.Parse(text);
            migration = _migrator.Migrate(root);
            settings = SettingsJson.Bind(root);
        }
        catch (SettingsFormatException error)
        {
            return Recover(error, rawText: text, rawLength: fileLength, readGeneration);
        }

        SettingsCorrections corrections = SettingsValidator.Validate(settings);
        if (migration.Changed || corrections.RemovedSecretLikeMembers)
        {
            // Persist the new schema, and never leave a plain-text key the validator dropped on disk,
            // unless a newer save already won while this Load was migrating.
            SaveWriteBackIfCurrent(settings, readGeneration);
        }

        SettingsLoadStatus status = migration.Changed ? SettingsLoadStatus.Migrated : SettingsLoadStatus.Loaded;
        return new SettingsLoadResult(settings, status, corrections, migration);
    }

    /// <summary>Writes <paramref name="settings"/> now, replacing any pending scheduled save.</summary>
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

    private static string PrepareSnapshot(AppSettings settings)
    {
        string json = SettingsJson.Serialize(settings);
        int byteCount = Utf8NoBom.GetByteCount(json);
        if (byteCount > MaxFileBytes)
        {
            throw new InvalidOperationException($"Settings document is {byteCount} bytes, exceeding the {MaxFileBytes}-byte limit.");
        }

        return json;
    }

    // Write-back during Load: skip if a newer save arrived since ReadRaw(); on I/O failure keep pending and report.
    private void SaveWriteBackIfCurrent(AppSettings settings, long readGeneration)
    {
        string json = PrepareSnapshot(settings);
        Exception? failure = null;
        lock (_writeGate)
        {
            lock (_pendingGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_writeGeneration != readGeneration || _pending is not null)
                {
                    return;
                }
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

                failure = error;
            }
        }

        if (failure is not null)
        {
            SaveFailed?.Invoke(this, new SettingsSaveFailedEventArgs(failure));
        }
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

    private SettingsLoadResult Recover(SettingsFormatException error, string? rawText, long rawLength, long readGeneration)
    {
        var defaults = new AppSettings();
        string defaultsJson = PrepareSnapshot(defaults);
        string backupContent = BuildSanitizedBackup(rawText, rawLength, error);
        string? backup = BackupPath;
        Exception? saveFailure = null;

        lock (_writeGate)
        {
            lock (_pendingGate)
            {
                if (_disposed || _writeGeneration != readGeneration || _pending is not null)
                {
                    // A newer valid save replaced the corrupt file while Load was parsing; leave it untouched.
                    return new SettingsLoadResult(defaults, SettingsLoadStatus.Recovered, [], null, null, error);
                }
            }

            try
            {
                WriteAtomicTo(BackupPath, backupContent);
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

                    saveFailure = writeError;
                }
            }
        }

        if (saveFailure is not null)
        {
            SaveFailed?.Invoke(this, new SettingsSaveFailedEventArgs(saveFailure));
        }

        return new SettingsLoadResult(defaults, SettingsLoadStatus.Recovered, [], null, backup, error);
    }

    private string BuildSanitizedBackup(string? rawText, long rawLength, SettingsFormatException error)
    {
        if (rawText is not null && SettingsJson.TrySanitizeRawJson(rawText) is string sanitized)
        {
            return sanitized;
        }

        var diagnostic = new JsonObject
        {
            ["recoveredAt"] = _time.GetUtcNow().ToString("O"),
            ["reason"] = error.Message,
            ["originalBytes"] = rawLength,
            ["note"] = "Original settings file could not be parsed safely and was omitted to avoid retaining plaintext credentials.",
        };
        return diagnostic.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
    }

    private (string? Text, long Length, bool Oversized) ReadRaw()
    {
        string? text = null;
        long length = 0;
        bool oversized = false;
        try
        {
            WithRetry(() =>
            {
                // Share Delete so a concurrent save can rename over the file while it is being read.
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                length = stream.Length;
                if (length > MaxFileBytes)
                {
                    oversized = true;
                    text = null;
                    return;
                }

                using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                text = reader.ReadToEnd();
            });
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, 0, false);
        }

        return (text, length, oversized);
    }

    private static void WriteAtomicTo(string targetPath, string content)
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
                // Owner-only (0600) from creation, and never widen an existing stricter mode (e.g. 0400).
                UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if (File.Exists(targetPath))
                {
                    try
                    {
                        UnixFileMode existing = File.GetUnixFileMode(targetPath);
                        UnixFileMode stricter = mode & existing;
                        if (stricter != UnixFileMode.None)
                        {
                            mode = stricter;
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                    }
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
}
