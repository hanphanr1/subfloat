using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using SubFloat.Core.Settings;

namespace SubFloat.Core.History;

/// <summary>
/// Local JSON Lines transcript history store (SPEC §4.8, §4.9, AC12).
/// Each recording session is stored in a single owner-only <c>.jsonl</c> file with one open writer per active
/// session (no per-entry open/close churn) and crash-safe flush per appended entry.
/// </summary>
/// <remarks>
/// Memory bounds:
/// <list type="bullet">
/// <item><description>Write line buffer is capped at <see cref="MaxLineBytes"/> (1 MiB) and trimmed back to 1 KiB whenever a single large entry expands it beyond 64 KiB. Records whose estimated UTF-8/JSON-escaped size exceeds the limit are rejected before serialisation, without allocating.</description></item>
/// <item><description>Streaming reads rent a 16 KiB chunk buffer from <see cref="ArrayPool{T}.Shared"/> and cap per-line accumulation at <see cref="MaxLineBytes"/> (1 MiB); longer lines are skipped without buffering past the limit.</description></item>
/// <item><description>Readers hold at most <see cref="ReadWindowEntries"/> entries and <see cref="ReadWindowMaxChars"/> characters back to sort them by start offset.</description></item>
/// <item><description>No background timers or polling threads are created.</description></item>
/// </list>
/// </remarks>
public sealed class HistoryStore
{
    /// <summary>Maximum UTF-8 byte length of a single JSONL line (1 MiB) on both write and read.</summary>
    public const int MaxLineBytes = 1 << 20;

    /// <summary>
    /// Maximum number of entries a reader holds back to return them sorted by start offset (stable by append order).
    /// Entries more than this many positions out of order are returned in file order, never dropped.
    /// </summary>
    public const int ReadWindowEntries = 256;

    /// <summary>Maximum total transcript characters (about 2 MiB of UTF-16) held in the read window.</summary>
    public const int ReadWindowMaxChars = 1 << 20;

    /// <summary>Maximum length of an optional <see cref="HistoryEntry.SegmentId"/>.</summary>
    public const int MaxSegmentIdLength = 128;

    /// <summary>Fixed chunk size (16 KiB) rented per streaming reader.</summary>
    internal const int ReadChunkBytes = 16 * 1024;

    internal const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Reported in a failed-file list when the history folder itself could not be listed.</summary>
    public const string UnlistableFolderMarker = "*.jsonl";

    private const string SessionTimestampFormat = "yyyyMMdd'T'HHmmssfff'Z'";
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<HistorySessionWriter> _activeWriters = [];
    private bool _enabled;

    /// <param name="directoryPath">Folder storing per-session <c>.jsonl</c> files.</param>
    /// <param name="timeProvider">Clock used for session timestamps, entry wall times, and retention cutoffs.</param>
    /// <param name="enabled">When <c>false</c>, no directory or file is created and no writes occur.</param>
    public HistoryStore(string directoryPath, TimeProvider? timeProvider = null, bool enabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        DirectoryPath = Path.GetFullPath(directoryPath);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _enabled = enabled;
    }

    /// <summary>Creates a store using <see cref="AppPaths.HistoryDirectory"/> and <see cref="HistorySettings"/>.</summary>
    public HistoryStore(AppPaths paths, HistorySettings settings, TimeProvider? timeProvider = null)
        : this(
            (paths ?? throw new ArgumentNullException(nameof(paths))).HistoryDirectory,
            timeProvider,
            (settings ?? throw new ArgumentNullException(nameof(settings))).Enabled)
    {
    }

    public string DirectoryPath { get; }

    /// <summary>
    /// Controls whether history writes are permitted. When <c>false</c>, <see cref="StartSession"/> creates no files
    /// and any open <see cref="HistorySessionWriter"/> skips further disk writes.
    /// </summary>
    public bool IsEnabled
    {
        get => Volatile.Read(ref _enabled);
        set => Volatile.Write(ref _enabled, value);
    }

    /// <summary>Test seam: deletes one session file. Defaults to <see cref="File.Delete(string)"/>.</summary>
    internal Action<string> DeleteFileAction { get; set; } = File.Delete;

    /// <summary>Test seam: wraps each session write stream (for example to inject I/O faults).</summary>
    internal Func<Stream, Stream>? WriterStreamWrapper { get; set; }

    /// <summary>Applies <see cref="HistorySettings.Enabled"/> from settings.</summary>
    public void ApplySettings(HistorySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        IsEnabled = settings.Enabled;
    }

    /// <summary>
    /// Starts a new recording session. When <see cref="IsEnabled"/> is <c>false</c>, returns a non-recording writer
    /// without creating the history directory or touching the filesystem.
    /// </summary>
    public HistorySessionWriter StartSession(
        string? title = null,
        string? sourceLanguage = null,
        string? targetLanguage = null)
    {
        DateTimeOffset startedAt = _timeProvider.GetUtcNow();
        string normalizedTitle = string.IsNullOrWhiteSpace(title) ? string.Empty : title.Trim();
        string? optionalTitle = normalizedTitle.Length == 0 ? null : normalizedTitle;

        if (HistoryJson.RecordOverheadBytes
            + HistoryJson.EstimateStringBytes(optionalTitle)
            + HistoryJson.EstimateStringBytes(sourceLanguage)
            + HistoryJson.EstimateStringBytes(targetLanguage) > MaxLineBytes)
        {
            throw new InvalidOperationException($"History line exceeds the {MaxLineBytes}-byte limit.");
        }

        if (!IsEnabled)
        {
            var disabledSession = new HistorySession(
                Id: GenerateSessionId(startedAt),
                StartedAt: startedAt,
                Title: optionalTitle,
                SourceLanguage: NormalizeOptionalCode(sourceLanguage),
                TargetLanguage: NormalizeOptionalCode(targetLanguage));
            return new HistorySessionWriter(this, disabledSession, stream: null, filePath: null);
        }

        Directory.CreateDirectory(DirectoryPath);

        Stream? stream = null;
        string? createdPath = null;
        HistorySession? session = null;

        try
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                string id = GenerateSessionId(startedAt);
                string path = HistoryFileName.ResolveSessionPath(DirectoryPath, id);
                try
                {
                    FileStream file = OpenNewSessionStream(path);
                    stream = file;
                    createdPath = path;
                    stream = WrapWriterStream(file);
                    session = new HistorySession(
                        Id: id,
                        StartedAt: startedAt,
                        Title: optionalTitle,
                        SourceLanguage: NormalizeOptionalCode(sourceLanguage),
                        TargetLanguage: NormalizeOptionalCode(targetLanguage));
                    break;
                }
                catch (IOException) when (File.Exists(path) && attempt < 7)
                {
                }
            }

            if (stream is null || session is null)
            {
                throw new IOException("Could not allocate a unique history session file.");
            }

            var writer = new HistorySessionWriter(this, session, stream, createdPath);
            stream = null; // Ownership transferred to writer.

            try
            {
                writer.WriteSessionHeader();
            }
            catch
            {
                writer.Dispose();
                throw;
            }

            lock (_gate)
            {
                _activeWriters.Add(writer);
            }

            return writer;
        }
        catch
        {
            stream?.Dispose();
            if (createdPath is not null)
            {
                TryDeleteFile(createdPath);
            }

            throw;
        }
    }

    /// <summary>
    /// Lists recorded sessions sorted newest first. Reads only the first line of each session file.
    /// Does not create <see cref="DirectoryPath"/> if it does not exist.
    /// </summary>
    public IReadOnlyList<HistorySession> ListSessions()
    {
        if (!Directory.Exists(DirectoryPath))
        {
            return [];
        }

        var sessions = new List<HistorySession>();
        foreach (string filePath in Directory.EnumerateFiles(DirectoryPath, "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            string stem = Path.GetFileNameWithoutExtension(filePath);
            if (!HistoryFileName.IsValidSessionId(stem))
            {
                continue;
            }

            if (TryReadSessionMetadata(filePath, stem, out HistorySession? session) && session is not null)
            {
                sessions.Add(session);
            }
        }

        sessions.Sort(static (left, right) =>
        {
            int byTime = right.StartedAt.CompareTo(left.StartedAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(right.Id, left.Id);
        });

        return sessions;
    }

    /// <summary>Returns metadata for a single session, or <c>null</c> when it does not exist.</summary>
    public HistorySession? GetSession(string sessionId)
    {
        string path = HistoryFileName.ResolveSessionPath(DirectoryPath, sessionId);
        if (!File.Exists(path))
        {
            return null;
        }

        return TryReadSessionMetadata(path, sessionId, out HistorySession? session) ? session : null;
    }

    /// <summary>
    /// Lazily streams entries from a session file without loading the whole transcript into memory.
    /// Entries are returned sorted by start offset (stable by append order) within a bounded window of
    /// <see cref="ReadWindowEntries"/> entries / <see cref="ReadWindowMaxChars"/> characters, so entries appended
    /// slightly out of order come back in time order; an entry further out of order is returned later, never dropped.
    /// Lines longer than <see cref="MaxLineBytes"/> (1 MiB) and truncated/malformed lines are skipped cleanly.
    /// Returns an empty sequence if the session file does not exist.
    /// </summary>
    /// <remarks>
    /// Late <c>"translation"</c> patch records (<see cref="HistorySessionWriter.AppendTranslation"/>) are merged into the
    /// entry with the same <see cref="HistoryEntry.SegmentId"/> while it is still in the read window; the latest patch
    /// wins. Patches whose entry is not in the window are ignored.
    /// </remarks>
    public IEnumerable<HistoryEntry> ReadEntries(string sessionId) => ReadEntries(sessionId, statistics: null);

    /// <summary>Same as <see cref="ReadEntries(string)"/>, also counting ignored patches into <paramref name="statistics"/>.</summary>
    public IEnumerable<HistoryEntry> ReadEntries(string sessionId, HistoryReadStatistics? statistics)
    {
        string path = HistoryFileName.ResolveSessionPath(DirectoryPath, sessionId);
        return ReadEntriesCore(path, statistics);
    }

    /// <summary>
    /// Deletes a single session file. If an active writer in this store owns the session, it is detached and closed
    /// first so deletion succeeds cleanly on Windows as well as Linux. Never throws for an undeletable file.
    /// </summary>
    /// <returns><c>true</c> when the file was deleted; <c>false</c> when it did not exist or could not be deleted.</returns>
    public bool DeleteSession(string sessionId) => DeleteSession(sessionId, out _);

    /// <summary>Same as <see cref="DeleteSession(string)"/>, also reporting the file name when it could not be deleted.</summary>
    /// <param name="sessionId">Session to delete.</param>
    /// <param name="failedFileNames">File name (no folder, no transcript text) of the session file if it could not be deleted; otherwise empty.</param>
    public bool DeleteSession(string sessionId, out IReadOnlyList<string> failedFileNames)
    {
        string path = HistoryFileName.ResolveSessionPath(DirectoryPath, sessionId);
        failedFileNames = [];

        List<HistorySessionWriter>? toDetach = null;
        lock (_gate)
        {
            for (int i = _activeWriters.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_activeWriters[i].Session.Id, sessionId, StringComparison.Ordinal))
                {
                    toDetach ??= [];
                    toDetach.Add(_activeWriters[i]);
                    _activeWriters.RemoveAt(i);
                }
            }
        }

        if (toDetach is not null)
        {
            foreach (HistorySessionWriter writer in toDetach)
            {
                writer.DetachAndClose();
            }
        }

        if (!File.Exists(path))
        {
            return false;
        }

        List<string>? failed = null;
        bool deleted = TryDeleteSessionFile(path, ref failed);
        failedFileNames = failed ?? (IReadOnlyList<string>)[];
        return deleted;
    }

    /// <summary>
    /// Deletes all session <c>.jsonl</c> files in <see cref="DirectoryPath"/>, detaching any active writers owned by
    /// this store. Does not create <see cref="DirectoryPath"/> if absent. A file that cannot be deleted (read-only,
    /// locked by another program) is skipped and the remaining files are still deleted; nothing is thrown for it.
    /// </summary>
    /// <returns>The number of session files deleted.</returns>
    public int DeleteAll() => DeleteAll(out _);

    /// <summary>Same as <see cref="DeleteAll()"/>, also reporting the files that could not be deleted.</summary>
    /// <param name="failedFileNames">
    /// File names (no folder, no transcript text) that could not be deleted, or <see cref="UnlistableFolderMarker"/>
    /// if the folder could not be listed; empty when everything was deleted.
    /// </param>
    public int DeleteAll(out IReadOnlyList<string> failedFileNames)
    {
        failedFileNames = [];
        HistorySessionWriter[] toDetach;
        lock (_gate)
        {
            toDetach = [.. _activeWriters];
            _activeWriters.Clear();
        }

        foreach (HistorySessionWriter writer in toDetach)
        {
            writer.DetachAndClose();
        }

        if (!Directory.Exists(DirectoryPath))
        {
            return 0;
        }

        int deleted = 0;
        List<string>? failed = null;
        try
        {
            foreach (string filePath in Directory.EnumerateFiles(DirectoryPath, "*.jsonl", SearchOption.TopDirectoryOnly))
            {
                if (TryDeleteSessionFile(filePath, ref failed))
                {
                    deleted++;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            (failed ??= []).Add(UnlistableFolderMarker);
        }

        failedFileNames = failed ?? (IReadOnlyList<string>)[];
        return deleted;
    }

    /// <summary>
    /// Removes only whole sessions whose start timestamp is strictly older than <paramref name="retentionDays"/> days
    /// before the injected <see cref="TimeProvider"/> UTC clock. Active sessions currently open in this store and
    /// unrelated non-<c>.jsonl</c> files are never removed.
    /// </summary>
    /// <remarks>An expired file that cannot be deleted is skipped; the purge continues with the other files.</remarks>
    /// <returns>The number of expired session files deleted.</returns>
    public int PurgeExpiredSessions(int retentionDays) => PurgeExpiredSessions(retentionDays, out _);

    /// <summary>Same as <see cref="PurgeExpiredSessions(int)"/>, also reporting expired files that could not be deleted.</summary>
    /// <param name="retentionDays">Sessions strictly older than this many days are removed.</param>
    /// <param name="failedFileNames">
    /// File names (no folder, no transcript text) that could not be deleted, or <see cref="UnlistableFolderMarker"/>
    /// if the folder could not be listed; empty when every expired file was deleted.
    /// </param>
    public int PurgeExpiredSessions(int retentionDays, out IReadOnlyList<string> failedFileNames)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retentionDays, SettingsLimits.MinRetentionDays);
        failedFileNames = [];

        if (!Directory.Exists(DirectoryPath))
        {
            return 0;
        }

        DateTimeOffset cutoff = _timeProvider.GetUtcNow() - TimeSpan.FromDays(retentionDays);
        HashSet<string> activeIds = SnapshotActiveSessionIds();

        int removed = 0;
        List<string>? failed = null;
        try
        {
            foreach (string filePath in Directory.EnumerateFiles(DirectoryPath, "*.jsonl", SearchOption.TopDirectoryOnly))
            {
                string stem = Path.GetFileNameWithoutExtension(filePath);
                if (!HistoryFileName.IsValidSessionId(stem) || activeIds.Contains(stem))
                {
                    continue;
                }

                if (TryReadSessionMetadata(filePath, stem, out HistorySession? session)
                    && session is not null
                    && session.StartedAt < cutoff
                    && TryDeleteSessionFile(filePath, ref failed))
                {
                    removed++;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            (failed ??= []).Add(UnlistableFolderMarker);
        }

        failedFileNames = failed ?? (IReadOnlyList<string>)[];
        return removed;
    }

    /// <summary>Removes expired sessions using <see cref="HistorySettings.RetentionDays"/>.</summary>
    public int PurgeExpiredSessions(HistorySettings settings) => PurgeExpiredSessions(settings, out _);

    /// <summary>Removes expired sessions using <see cref="HistorySettings.RetentionDays"/>, reporting undeletable files.</summary>
    public int PurgeExpiredSessions(HistorySettings settings, out IReadOnlyList<string> failedFileNames)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return PurgeExpiredSessions(settings.RetentionDays, out failedFileNames);
    }

    internal DateTimeOffset GetUtcNow() => _timeProvider.GetUtcNow();

    /// <summary>
    /// Reopens an existing session file for appending after a write fault. Never creates the file: a session deleted
    /// in the meantime stays deleted.
    /// </summary>
    internal Stream OpenSessionForAppend(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Write,
            Share = FileShare.Read | FileShare.Delete,
            BufferSize = 0,
        };

        var stream = new FileStream(path, options);
        try
        {
            stream.Seek(0, SeekOrigin.End);
            return WrapWriterStream(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private Stream WrapWriterStream(FileStream stream) => WriterStreamWrapper is { } wrap ? wrap(stream) : stream;

    internal void Unregister(HistorySessionWriter writer)
    {
        lock (_gate)
        {
            _activeWriters.Remove(writer);
        }
    }

    /// <summary>
    /// Deletes one session file. A vanished file counts as not deleted; a read-only or locked file is recorded in
    /// <paramref name="failed"/> by file name only and never throws.
    /// </summary>
    private bool TryDeleteSessionFile(string path, ref List<string>? failed)
    {
        try
        {
            DeleteFileAction(path);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            (failed ??= []).Add(Path.GetFileName(path));
            return false;
        }
    }

    private HashSet<string> SnapshotActiveSessionIds()
    {
        lock (_gate)
        {
            var ids = new HashSet<string>(_activeWriters.Count, StringComparer.Ordinal);
            foreach (HistorySessionWriter writer in _activeWriters)
            {
                ids.Add(writer.Session.Id);
            }

            return ids;
        }
    }

    private static IEnumerable<HistoryEntry> ReadEntriesCore(string path, HistoryReadStatistics? statistics)
    {
        FileStream? stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            yield break;
        }

        var window = new ReadWindow();
        using (stream)
        using (var reader = new BoundedUtf8LineReader(stream, MaxLineBytes))
        {
            bool isFirstLine = true;
            while (reader.TryReadLine(out ReadOnlyMemory<byte> line, out bool oversized))
            {
                bool first = isFirstLine;
                isFirstLine = false;

                if (oversized || line.IsEmpty)
                {
                    continue;
                }

                ReadOnlySpan<byte> span = TrimLine(line.Span, stripBom: first);
                if (span.IsEmpty)
                {
                    continue;
                }

                HistoryRecordKind kind = HistoryJson.TryReadRecord(span, out HistoryEntry? entry, out HistoryTranslationPatch patch);
                if (kind == HistoryRecordKind.Entry && entry is not null)
                {
                    window.Add(entry);
                }
                else if (kind == HistoryRecordKind.TranslationPatch && !window.TryApplyPatch(patch) && statistics is not null)
                {
                    statistics.IgnoredTranslationPatches++;
                }

                while (window.IsOverBudget)
                {
                    yield return window.RemoveFirst();
                }
            }
        }

        while (window.Count > 0)
        {
            yield return window.RemoveFirst();
        }
    }

    private static bool TryReadSessionMetadata(string filePath, string canonicalSessionId, out HistorySession? session)
    {
        session = null;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            using var reader = new BoundedUtf8LineReader(stream, MaxLineBytes);

            if (reader.TryReadLine(out ReadOnlyMemory<byte> firstLine, out bool oversized) && !oversized && !firstLine.IsEmpty)
            {
                ReadOnlySpan<byte> span = TrimLine(firstLine.Span, stripBom: true);
                if (!span.IsEmpty && HistoryJson.TryReadSessionHeader(span, canonicalSessionId, out session) && session is not null)
                {
                    return true;
                }
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (TryParseTimestampFromSessionId(canonicalSessionId, out DateTimeOffset parsedTimestamp))
        {
            session = new HistorySession(canonicalSessionId, parsedTimestamp);
            return true;
        }

        return false;
    }

    private static ReadOnlySpan<byte> TrimLine(ReadOnlySpan<byte> span, bool stripBom)
    {
        if (stripBom && span.StartsWith(Utf8Bom))
        {
            span = span[Utf8Bom.Length..];
        }

        if (span.Length > 0 && span[^1] == (byte)'\r')
        {
            span = span[..^1];
        }

        int start = 0;
        while (start < span.Length && IsAsciiWhitespace(span[start]))
        {
            start++;
        }

        int end = span.Length;
        while (end > start && IsAsciiWhitespace(span[end - 1]))
        {
            end--;
        }

        return span[start..end];
    }

    private static bool IsAsciiWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static string GenerateSessionId(DateTimeOffset startedAt)
    {
        Span<byte> randomBytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(randomBytes);
        string stamp = startedAt.UtcDateTime.ToString(SessionTimestampFormat, CultureInfo.InvariantCulture);
        return $"{stamp}-{Convert.ToHexStringLower(randomBytes)}";
    }

    private static bool TryParseTimestampFromSessionId(string sessionId, out DateTimeOffset timestamp)
    {
        const int stampLength = 19; // yyyyMMddTHHmmssfffZ
        if (sessionId.Length >= stampLength
            && DateTimeOffset.TryParseExact(
                sessionId.AsSpan(0, stampLength),
                SessionTimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out timestamp))
        {
            return true;
        }

        timestamp = default;
        return false;
    }

    private static FileStream OpenNewSessionStream(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.Read | FileShare.Delete,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerReadWrite;
        }

        return new FileStream(path, options);
    }

    private static string? NormalizeOptionalCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Bounded reorder buffer: keeps entries sorted by start offset (stable by arrival) and reports when it holds more
    /// than <see cref="ReadWindowEntries"/> entries or <see cref="ReadWindowMaxChars"/> characters.
    /// </summary>
    private sealed class ReadWindow
    {
        private readonly List<Slot> _slots = new(capacity: 16);
        private long _nextSequence;
        private long _chars;

        public int Count => _slots.Count;

        public bool IsOverBudget => _slots.Count > ReadWindowEntries || (_slots.Count > 0 && _chars > ReadWindowMaxChars);

        public void Add(HistoryEntry entry)
        {
            // Upper bound: insert after every entry with the same or an earlier start (stable for ties).
            int low = 0;
            int high = _slots.Count;
            while (low < high)
            {
                int middle = low + ((high - low) / 2);
                if (_slots[middle].Entry.StartOffset <= entry.StartOffset)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            int chars = CharCount(entry);
            _slots.Insert(low, new Slot(entry, _nextSequence++, chars));
            _chars += chars;
        }

        /// <summary>Merges a well-formed patch into the latest-appended entry with its segment id.</summary>
        public bool TryApplyPatch(in HistoryTranslationPatch patch)
        {
            if (!patch.IsWellFormed)
            {
                return false;
            }

            int match = -1;
            long matchSequence = long.MinValue;
            for (int i = 0; i < _slots.Count; i++)
            {
                Slot slot = _slots[i];
                if (slot.Sequence > matchSequence
                    && string.Equals(slot.Entry.SegmentId, patch.SegmentId, StringComparison.Ordinal))
                {
                    match = i;
                    matchSequence = slot.Sequence;
                }
            }

            if (match < 0)
            {
                return false;
            }

            Slot target = _slots[match];
            HistoryEntry patched = target.Entry with
            {
                TranslationText = patch.TranslationText,
                TargetLanguage = patch.TargetLanguage ?? target.Entry.TargetLanguage,
            };
            int chars = CharCount(patched);
            _slots[match] = target with { Entry = patched, Chars = chars };
            _chars += chars - target.Chars;
            return true;
        }

        public HistoryEntry RemoveFirst()
        {
            Slot first = _slots[0];
            _slots.RemoveAt(0);
            _chars -= first.Chars;
            return first.Entry;
        }

        private static int CharCount(HistoryEntry entry) =>
            entry.SourceText.Length + (entry.TranslationText?.Length ?? 0);

        private readonly record struct Slot(HistoryEntry Entry, long Sequence, int Chars);
    }

    /// <summary>
    /// Streaming UTF-8 line reader backed by a pooled 16 KiB read chunk and a line buffer strictly capped at
    /// <c>maxLineBytes</c>. Lines exceeding the cap are drained to the next newline without allocating further memory.
    /// </summary>
    private sealed class BoundedUtf8LineReader : IDisposable
    {
        private const int InitialLineCapacity = 1024;
        private const int TrimLineCapacityThreshold = 64 * 1024;

        private readonly FileStream _stream;
        private readonly int _maxLineBytes;
        private byte[] _chunk;
        private int _chunkOffset;
        private int _chunkCount;
        private byte[] _lineBuffer;
        private bool _eof;

        public BoundedUtf8LineReader(FileStream stream, int maxLineBytes)
        {
            _stream = stream;
            _maxLineBytes = maxLineBytes;
            _chunk = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
            _lineBuffer = new byte[InitialLineCapacity];
        }

        public bool TryReadLine(out ReadOnlyMemory<byte> line, out bool oversized)
        {
            line = ReadOnlyMemory<byte>.Empty;
            oversized = false;

            if (_lineBuffer.Length > TrimLineCapacityThreshold)
            {
                _lineBuffer = new byte[InitialLineCapacity];
            }

            int lineLength = 0;
            bool sawAnyByte = false;

            while (true)
            {
                if (_chunkOffset == _chunkCount)
                {
                    if (_eof)
                    {
                        break;
                    }

                    int read = _stream.Read(_chunk, 0, ReadChunkBytes);
                    _chunkOffset = 0;
                    _chunkCount = read;
                    if (read == 0)
                    {
                        _eof = true;
                        break;
                    }
                }

                sawAnyByte = true;
                ReadOnlySpan<byte> available = _chunk.AsSpan(_chunkOffset, _chunkCount - _chunkOffset);
                int newlineIndex = available.IndexOf((byte)'\n');
                ReadOnlySpan<byte> segment = newlineIndex >= 0 ? available[..newlineIndex] : available;

                if (!oversized)
                {
                    int newLength = lineLength + segment.Length;
                    if (newLength > _maxLineBytes)
                    {
                        oversized = true;
                        lineLength = 0;
                    }
                    else if (segment.Length > 0)
                    {
                        EnsureCapacity(newLength);
                        segment.CopyTo(_lineBuffer.AsSpan(lineLength));
                        lineLength = newLength;
                    }
                }

                if (newlineIndex >= 0)
                {
                    _chunkOffset += newlineIndex + 1;
                    line = oversized ? ReadOnlyMemory<byte>.Empty : _lineBuffer.AsMemory(0, lineLength);
                    return true;
                }

                _chunkOffset = _chunkCount;
            }

            if (!sawAnyByte)
            {
                return false;
            }

            line = oversized ? ReadOnlyMemory<byte>.Empty : _lineBuffer.AsMemory(0, lineLength);
            return true;
        }

        public void Dispose()
        {
            byte[] chunk = Interlocked.Exchange(ref _chunk, []);
            if (chunk.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }

        private void EnsureCapacity(int required)
        {
            if (required <= _lineBuffer.Length)
            {
                return;
            }

            int nextCapacity = _lineBuffer.Length;
            while (nextCapacity < required)
            {
                nextCapacity = Math.Min(_maxLineBytes, nextCapacity * 2);
            }

            Array.Resize(ref _lineBuffer, nextCapacity);
        }
    }
}

/// <summary>
/// Active session writer that keeps a single open file handle for the duration of a recording session and flushes
/// each appended JSONL entry to disk. Dispose when the session ends to release the handle and write buffer; a writer
/// that is never disposed keeps its file handle open and stays registered with its <see cref="HistoryStore"/>.
/// </summary>
/// <remarks>
/// I/O failures while appending (disk full, removed drive, access denied) never escape: the write returns
/// <c>false</c>, the writer becomes <see cref="IsFaulted"/> (and stops <see cref="IsRecording"/>), its file handle is
/// released, and later writes are refused until <see cref="TryRecover"/> succeeds. A failed write may leave a torn,
/// unterminated line; recovery first terminates it with <c>\n</c> so the next entry is never merged into it (the torn
/// line is skipped when reading). The failed entry itself may or may not have reached the disk.
/// </remarks>
public sealed class HistorySessionWriter : IDisposable
{
    private const int InitialBufferBytes = 1024;
    private const int TrimBufferThresholdBytes = 64 * 1024;

    private readonly HistoryStore _store;
    private readonly Lock _writeGate = new();
    private readonly string? _filePath;
    private Stream? _stream;
    private ArrayBufferWriter<byte>? _buffer;
    private Utf8JsonWriter? _jsonWriter;
    private bool _detached;
    private bool _disposed;
    private bool _faulted;

    internal HistorySessionWriter(HistoryStore store, HistorySession session, Stream? stream, string? filePath)
    {
        _store = store;
        Session = session;
        _stream = stream;
        _filePath = stream is null ? null : filePath;
        if (stream is not null)
        {
            _buffer = new ArrayBufferWriter<byte>(InitialBufferBytes);
            _jsonWriter = new Utf8JsonWriter(_buffer, HistoryJson.WriterOptions);
        }
    }

    public HistorySession Session { get; }

    /// <summary><c>true</c> while this writer is open, attached, not faulted, and history recording is enabled.</summary>
    public bool IsRecording
    {
        get
        {
            lock (_writeGate)
            {
                return !_disposed && !_detached && !_faulted && _stream is not null && _store.IsEnabled;
            }
        }
    }

    /// <summary>
    /// <c>true</c> after a write or flush failed with an I/O error; writes are refused until <see cref="TryRecover"/>
    /// succeeds.
    /// </summary>
    public bool IsFaulted
    {
        get
        {
            lock (_writeGate)
            {
                return _faulted;
            }
        }
    }

    /// <summary>
    /// Creates an entry stamped with the store's <see cref="TimeProvider"/> UTC wall clock and appends it to disk
    /// (when recording is enabled). Check <see cref="IsFaulted"/> to learn whether an I/O failure stopped the write.
    /// </summary>
    public HistoryEntry Append(
        TimeSpan startOffset,
        TimeSpan endOffset,
        string sourceText,
        string? sourceLanguage = null,
        string? translationText = null,
        string? targetLanguage = null,
        string? segmentId = null)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ValidateOffsets(startOffset, endOffset);
        ValidateSegmentId(segmentId, required: false);

        var entry = new HistoryEntry(
            StartOffset: startOffset,
            EndOffset: endOffset,
            RecordedAt: _store.GetUtcNow(),
            SourceText: sourceText,
            SourceLanguage: sourceLanguage,
            TranslationText: translationText,
            TargetLanguage: targetLanguage,
            SegmentId: segmentId);

        Append(entry);
        return entry;
    }

    /// <summary>Appends a pre-constructed <see cref="HistoryEntry"/> and flushes it to disk.</summary>
    /// <returns>
    /// <c>true</c> when the entry was written; <c>false</c> when recording is off, the writer is detached or faulted,
    /// or this write failed with an I/O error (the writer is then <see cref="IsFaulted"/>).
    /// </returns>
    public bool Append(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(entry.SourceText);
        ValidateOffsets(entry.StartOffset, entry.EndOffset);
        ValidateSegmentId(entry.SegmentId, required: false);
        ThrowIfOverLineBudget(
            HistoryJson.EstimateStringBytes(entry.SourceText)
            + HistoryJson.EstimateStringBytes(entry.TranslationText)
            + HistoryJson.EstimateStringBytes(entry.SourceLanguage)
            + HistoryJson.EstimateStringBytes(entry.TargetLanguage)
            + HistoryJson.EstimateStringBytes(entry.SegmentId));

        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CanWriteLocked()
                && TryWriteLineLocked(static (writer, state) => HistoryJson.WriteEntry(writer, state), entry);
        }
    }

    /// <summary>
    /// Appends a <c>"translation"</c> patch record that attaches <paramref name="translationText"/> to the entry with
    /// <paramref name="segmentId"/> when the session is read (see <see cref="HistoryStore.ReadEntries(string)"/>). The
    /// file stays append-only; earlier lines are never rewritten.
    /// </summary>
    /// <param name="segmentId">Segment id of an entry appended earlier in this session.</param>
    /// <param name="translationText">Late translation text.</param>
    /// <param name="targetLanguage">Target language; <c>null</c> keeps the entry's own <see cref="HistoryEntry.TargetLanguage"/>.</param>
    /// <returns>
    /// <c>true</c> when the patch was written; <c>false</c> when recording is off, the writer is detached or faulted,
    /// or this write failed with an I/O error (the writer is then <see cref="IsFaulted"/>).
    /// </returns>
    public bool AppendTranslation(string segmentId, string translationText, string? targetLanguage = null)
    {
        ValidateSegmentId(segmentId, required: true);
        ArgumentNullException.ThrowIfNull(translationText);
        ThrowIfOverLineBudget(
            HistoryJson.EstimateStringBytes(translationText)
            + HistoryJson.EstimateStringBytes(segmentId)
            + HistoryJson.EstimateStringBytes(targetLanguage));

        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CanWriteLocked())
            {
                return false;
            }

            var patch = new HistoryTranslationPatch(segmentId, _store.GetUtcNow(), translationText, targetLanguage);
            return TryWriteLineLocked(static (writer, state) => HistoryJson.WriteTranslationPatch(writer, state), patch);
        }
    }

    /// <summary>Flushes any buffered data to disk. An I/O failure marks the writer <see cref="IsFaulted"/> instead of throwing.</summary>
    public void Flush()
    {
        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_detached || _faulted || _stream is null)
            {
                return;
            }

            try
            {
                FlushToDisk(_stream);
            }
            catch (Exception error) when (IsIoFailure(error))
            {
                MarkFaultedLocked();
            }
        }
    }

    /// <summary>
    /// Recovers a <see cref="IsFaulted"/> writer: reopens its session file (never recreating a deleted one), terminates
    /// any torn line with <c>\n</c>, and flushes. Call it before the next segment; it does nothing on its own timer.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the writer can record again (or was not faulted); <c>false</c> when it is still faulted, was
    /// detached, history is disabled, or it never had a file.
    /// </returns>
    public bool TryRecover()
    {
        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_detached || _filePath is null || !_store.IsEnabled)
            {
                return false;
            }

            if (!_faulted)
            {
                return true;
            }

            Stream? reopened = null;
            try
            {
                reopened = _store.OpenSessionForAppend(_filePath);
                reopened.Write("\n"u8);
                FlushToDisk(reopened);
                _stream = reopened;
                reopened = null;
                _faulted = false;
                return true;
            }
            catch (Exception error) when (IsIoFailure(error))
            {
                return false;
            }
            finally
            {
                if (reopened is not null)
                {
                    DisposeQuietly(reopened);
                }
            }
        }
    }

    /// <summary>Closes the underlying session file handle and releases buffers. Safe to call multiple times.</summary>
    public void Dispose()
    {
        bool shouldUnregister;
        lock (_writeGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            shouldUnregister = _filePath is not null && !_detached;
            CloseResourcesLocked();
        }

        if (shouldUnregister)
        {
            _store.Unregister(this);
        }
    }

    internal void WriteSessionHeader()
    {
        lock (_writeGate)
        {
            if (_stream is null)
            {
                return;
            }

            WriteLineLocked(static (writer, state) => HistoryJson.WriteSessionHeader(writer, state), Session);
        }
    }

    internal void DetachAndClose()
    {
        lock (_writeGate)
        {
            _detached = true;
            CloseResourcesLocked();
        }
    }

    private bool CanWriteLocked() => !_detached && !_faulted && _stream is not null && _store.IsEnabled;

    /// <summary>Writes one line; an I/O failure faults the writer and returns <c>false</c>. Oversized lines still throw.</summary>
    private bool TryWriteLineLocked<TState>(Action<Utf8JsonWriter, TState> writePayload, TState state)
    {
        try
        {
            WriteLineLocked(writePayload, state);
            return true;
        }
        catch (Exception error) when (IsIoFailure(error))
        {
            MarkFaultedLocked();
            return false;
        }
    }

    private void MarkFaultedLocked()
    {
        _faulted = true;
        ResetOrTrimBufferLocked();
        if (_stream is not null)
        {
            DisposeQuietly(_stream);
            _stream = null;
        }
    }

    private void WriteLineLocked<TState>(Action<Utf8JsonWriter, TState> writePayload, TState state)
    {
        ArrayBufferWriter<byte> buffer = _buffer!;
        Utf8JsonWriter jsonWriter = _jsonWriter!;
        Stream stream = _stream!;

        buffer.ResetWrittenCount();
        jsonWriter.Reset(buffer);
        writePayload(jsonWriter, state);
        jsonWriter.Flush();

        if (buffer.WrittenCount > HistoryStore.MaxLineBytes)
        {
            ResetOrTrimBufferLocked();
            throw new InvalidOperationException($"History line exceeds the {HistoryStore.MaxLineBytes}-byte limit.");
        }

        Span<byte> newline = buffer.GetSpan(1);
        newline[0] = (byte)'\n';
        buffer.Advance(1);

        stream.Write(buffer.WrittenSpan);
        FlushToDisk(stream);
        ResetOrTrimBufferLocked();
    }

    private static void FlushToDisk(Stream stream)
    {
        if (stream is FileStream file)
        {
            file.Flush(flushToDisk: true);
        }
        else
        {
            stream.Flush();
        }
    }

    private static bool IsIoFailure(Exception error) => error is IOException or UnauthorizedAccessException;

    private static void DisposeQuietly(Stream stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (Exception error) when (IsIoFailure(error))
        {
        }
    }

    private void ResetOrTrimBufferLocked()
    {
        if (_buffer is null)
        {
            return;
        }

        if (_buffer.Capacity > TrimBufferThresholdBytes)
        {
            _buffer = new ArrayBufferWriter<byte>(InitialBufferBytes);
            _jsonWriter?.Reset(_buffer);
        }
        else
        {
            _buffer.ResetWrittenCount();
        }
    }

    private void CloseResourcesLocked()
    {
        _jsonWriter?.Dispose();
        _jsonWriter = null;
        if (_stream is not null)
        {
            DisposeQuietly(_stream);
            _stream = null;
        }

        _buffer = null;
    }

    /// <summary>
    /// Rejects a record whose estimated encoded size exceeds <see cref="HistoryStore.MaxLineBytes"/> before anything is
    /// serialised, so oversized input never allocates a large write buffer.
    /// </summary>
    private static void ThrowIfOverLineBudget(long estimatedPayloadBytes)
    {
        if (HistoryJson.RecordOverheadBytes + estimatedPayloadBytes > HistoryStore.MaxLineBytes)
        {
            throw new InvalidOperationException($"History line exceeds the {HistoryStore.MaxLineBytes}-byte limit.");
        }
    }

    private static void ValidateSegmentId(string? segmentId, bool required)
    {
        if (segmentId is null)
        {
            if (required)
            {
                throw new ArgumentNullException(nameof(segmentId));
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(segmentId))
        {
            throw new ArgumentException("Segment id cannot be empty or whitespace.", nameof(segmentId));
        }

        if (segmentId.Length > HistoryStore.MaxSegmentIdLength)
        {
            throw new ArgumentException($"Segment id exceeds {HistoryStore.MaxSegmentIdLength} characters.", nameof(segmentId));
        }
    }

    private static void ValidateOffsets(TimeSpan startOffset, TimeSpan endOffset)
    {
        if (startOffset < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(startOffset), "Start offset cannot be negative.");
        }

        if (endOffset < startOffset)
        {
            throw new ArgumentOutOfRangeException(nameof(endOffset), "End offset cannot precede start offset.");
        }
    }
}
