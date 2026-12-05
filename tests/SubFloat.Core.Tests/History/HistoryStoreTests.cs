using System.Text;
using SubFloat.Core.History;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.History;

public sealed class HistoryStoreTests
{
    [Fact]
    public void StartSessionAndAppend_RoundTripsSessionAndEntriesWithFakeTime()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        DateTimeOffset start = clock.GetUtcNow();

        var store = new HistoryStore(dir.Path, clock);
        string sessionId;
        HistoryEntry appended1;
        HistoryEntry appended2;

        using (HistorySessionWriter writer = store.StartSession(title: "Bài học 1", sourceLanguage: "en", targetLanguage: "vi"))
        {
            sessionId = writer.Session.Id;
            Assert.True(writer.IsRecording);
            Assert.Equal(start, writer.Session.StartedAt);

            clock.Advance(TimeSpan.FromSeconds(2));
            appended1 = writer.Append(
                TimeSpan.FromMilliseconds(500),
                TimeSpan.FromMilliseconds(2100),
                sourceText: "Welcome to SubFloat.",
                sourceLanguage: "en",
                translationText: "Chào mừng đến với SubFloat.",
                targetLanguage: "vi");

            clock.Advance(TimeSpan.FromSeconds(3));
            appended2 = writer.Append(
                TimeSpan.FromMilliseconds(2500),
                TimeSpan.FromMilliseconds(5000),
                sourceText: "こんにちは世界",
                sourceLanguage: "ja",
                translationText: null,
                targetLanguage: "vi");
        }

        IReadOnlyList<HistorySession> sessions = store.ListSessions();
        HistorySession session = Assert.Single(sessions);
        Assert.Equal(sessionId, session.Id);
        Assert.Equal(start, session.StartedAt);
        Assert.Equal("Bài học 1", session.Title);
        Assert.Equal("en", session.SourceLanguage);
        Assert.Equal("vi", session.TargetLanguage);

        HistoryEntry[] entries = store.ReadEntries(sessionId).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal(appended1, entries[0]);
        Assert.Equal(start.AddSeconds(2), entries[0].RecordedAt);
        Assert.Equal(appended2, entries[1]);
        Assert.Equal(start.AddSeconds(5), entries[1].RecordedAt);
        Assert.Null(entries[1].TranslationText);

        if (!OperatingSystem.IsWindows())
        {
            string filePath = dir.Combine(sessionId + ".jsonl");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(filePath));
        }
    }

    [Fact]
    public void Append_CrashSafeFlush_IsVisibleToConcurrentReaderBeforeSessionDispose()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        using HistorySessionWriter writer = store.StartSession(title: "Live");
        writer.Append(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "First live line", "en", "Dòng đầu", "vi");

        // Another store instance reading while the session writer is still open (no Dispose yet).
        var readerStore = new HistoryStore(dir.Path, clock);
        Assert.Single(readerStore.ListSessions());

        HistoryEntry[] firstRead = readerStore.ReadEntries(writer.Session.Id).ToArray();
        Assert.Single(firstRead);
        Assert.Equal("First live line", firstRead[0].SourceText);

        // Append a second entry using the same open writer (no open/close churn).
        clock.Advance(TimeSpan.FromSeconds(2));
        writer.Append(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "Second live line", "en");

        HistoryEntry[] secondRead = readerStore.ReadEntries(writer.Session.Id).ToArray();
        Assert.Equal(2, secondRead.Length);
        Assert.Equal("Second live line", secondRead[1].SourceText);
    }

    [Fact]
    public void ReadEntries_TruncatedLastLine_IsTolerated()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            writer.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), "Line one", "en", "Dòng một", "vi");
            writer.Append(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "Line two", "en", "Dòng hai", "vi");
        }

        // Simulate a crash mid-write on the last line (partial JSON + incomplete multi-byte UTF-8 sequence).
        string path = dir.Combine(sessionId + ".jsonl");
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            byte[] partialJson = Encoding.UTF8.GetBytes("{\"type\":\"entry\",\"sourceText\":\"Truncated ");
            stream.Write(partialJson);
            stream.Write([0xE2, 0x82]); // Truncated 3-byte UTF-8 character without newline
        }

        HistoryEntry[] entries = store.ReadEntries(sessionId).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("Line one", entries[0].SourceText);
        Assert.Equal("Line two", entries[1].SourceText);
    }

    [Fact]
    public void ReadEntries_OversizedLineExceedingLimit_IsSkippedWhileSurroundingEntriesAreRead()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            writer.Append(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Before oversized", "en");
        }

        // Append a synthetic > 1 MiB JSONL line followed by a valid entry line.
        string path = dir.Combine(sessionId + ".jsonl");
        string hugePayload = new('x', HistoryStore.MaxLineBytes + 4096);
        string oversizedLine = "{\"type\":\"entry\",\"startOffset\":\"00:00:03\",\"endOffset\":\"00:00:04\",\"recordedAt\":\"2026-12-04T00:00:04+00:00\",\"sourceText\":\"" + hugePayload + "\"}\n";
        string validAfterLine = "{\"type\":\"entry\",\"startOffset\":\"00:00:05\",\"endOffset\":\"00:00:06\",\"recordedAt\":\"2026-12-04T00:00:06+00:00\",\"sourceText\":\"After oversized\",\"sourceLanguage\":\"en\"}\n";

        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.UTF8.GetBytes(oversizedLine));
            stream.Write(Encoding.UTF8.GetBytes(validAfterLine));
        }

        HistoryEntry[] entries = store.ReadEntries(sessionId).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("Before oversized", entries[0].SourceText);
        Assert.Equal("After oversized", entries[1].SourceText);
    }

    [Fact]
    public void ReadEntries_StreamsLazilyWithoutMaterializingWholeSession()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            for (int i = 0; i < 25; i++)
            {
                writer.Append(TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + 1), $"Entry {i}", "en");
            }
        }

        // Validate lazily: enumerating only the first 3 yields the first 3 cleanly and disposes the file handle.
        HistoryEntry[] firstThree = store.ReadEntries(sessionId).Take(3).ToArray();
        Assert.Equal(3, firstThree.Length);
        Assert.Equal("Entry 0", firstThree[0].SourceText);
        Assert.Equal("Entry 2", firstThree[2].SourceText);

        // File must not be locked after partial enumeration finishes.
        Assert.True(store.DeleteSession(sessionId));
    }

    [Fact]
    public void PurgeExpiredSessions_RemovesOnlyWholeOldSessions()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        // Day 0: old session (will be 31 days old at purge time -> removed).
        string oldSessionId;
        using (HistorySessionWriter w = store.StartSession(title: "Old"))
        {
            oldSessionId = w.Session.Id;
            w.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), "Old line 1");
            w.Append(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "Old line 2");
        }

        // Day 1: exact boundary session (will be exactly 30 days old -> kept).
        clock.Advance(TimeSpan.FromDays(1));
        string boundarySessionId;
        using (HistorySessionWriter w = store.StartSession(title: "Boundary"))
        {
            boundarySessionId = w.Session.Id;
            w.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), "Boundary line");
        }

        // Day 25: recent session (will be 6 days old -> kept).
        clock.Advance(TimeSpan.FromDays(24));
        string recentSessionId;
        using (HistorySessionWriter w = store.StartSession(title: "Recent"))
        {
            recentSessionId = w.Session.Id;
            w.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), "Recent line 1");
            w.Append(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "Recent line 2");
        }

        // Unrelated file in directory must never be touched by retention purge.
        string unrelatedFile = dir.Combine("readme.txt");
        File.WriteAllText(unrelatedFile, "keep me");

        // Advance to day 31 and purge with 30-day retention.
        clock.Advance(TimeSpan.FromDays(6));
        int removed = store.PurgeExpiredSessions(retentionDays: 30);

        Assert.Equal(1, removed);
        Assert.False(File.Exists(dir.Combine(oldSessionId + ".jsonl")));
        Assert.True(File.Exists(dir.Combine(boundarySessionId + ".jsonl")));
        Assert.True(File.Exists(dir.Combine(recentSessionId + ".jsonl")));
        Assert.True(File.Exists(unrelatedFile));

        // Remaining sessions are untouched whole sessions (newest first).
        IReadOnlyList<HistorySession> remaining = store.ListSessions();
        Assert.Equal(2, remaining.Count);
        Assert.Equal(recentSessionId, remaining[0].Id);
        Assert.Equal(boundarySessionId, remaining[1].Id);
        Assert.Equal(2, store.ReadEntries(recentSessionId).Count());
    }

    [Fact]
    public void DisabledHistory_WritesZeroFilesAndCreatesNoDirectory()
    {
        using var root = new TempDirectory();
        string historyDir = root.Combine("history-disabled");
        var clock = new ManualTimeProvider();
        var paths = AppPaths.Resolve(root.Path, dataDirOverride: historyDir);
        var settings = new HistorySettings { Enabled = false, RetentionDays = 30 };

        var store = new HistoryStore(paths, settings, clock);
        Assert.False(store.IsEnabled);

        using (HistorySessionWriter writer = store.StartSession(title: "Should not write", sourceLanguage: "en", targetLanguage: "vi"))
        {
            Assert.False(writer.IsRecording);
            HistoryEntry entry = writer.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), "Private speech", "en", "Lời nói riêng tư", "vi");
            Assert.Equal("Private speech", entry.SourceText);
            writer.Flush();
        }

        Assert.False(Directory.Exists(paths.HistoryDirectory));
        Assert.Empty(store.ListSessions());
        Assert.Equal(0, store.PurgeExpiredSessions(settings));
        Assert.Equal(0, store.DeleteAll());
        Assert.False(Directory.Exists(paths.HistoryDirectory));
    }

    [Fact]
    public void TogglingOffMidSession_StopsWritingFurtherEntries()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock, enabled: true);

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            writer.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), "Recorded before off");

            store.ApplySettings(new HistorySettings { Enabled = false, RetentionDays = 30 });
            writer.Append(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), "Must not be written");
        }

        HistoryEntry[] entries = store.ReadEntries(sessionId).ToArray();
        Assert.Single(entries);
        Assert.Equal("Recorded before off", entries[0].SourceText);
    }

    [Fact]
    public void DeleteSessionAndDeleteAll_RemoveFilesCleanlyIncludingActiveSession()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        string s1;
        using (HistorySessionWriter w1 = store.StartSession(title: "One"))
        {
            s1 = w1.Session.Id;
            w1.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(1), "First");
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        string s2;
        using (HistorySessionWriter w2 = store.StartSession(title: "Two"))
        {
            s2 = w2.Session.Id;
            w2.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(1), "Second");
        }

        Assert.True(store.DeleteSession(s1));
        Assert.False(store.DeleteSession(s1));
        Assert.Single(store.ListSessions());

        // Start an active session and call DeleteAll while it is still open.
        clock.Advance(TimeSpan.FromMinutes(1));
        using (HistorySessionWriter active = store.StartSession(title: "Active"))
        {
            active.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(1), "Live");

            int deleted = store.DeleteAll();
            Assert.Equal(2, deleted);
            Assert.Empty(store.ListSessions());
            Assert.Empty(Directory.GetFiles(dir.Path, "*.jsonl"));

            // Subsequent appends on the detached writer must safely no-op and never recreate the deleted file.
            Assert.False(active.IsRecording);
            active.Append(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), "After delete all");
            Assert.Empty(Directory.GetFiles(dir.Path, "*.jsonl"));
        }

        Assert.Null(store.GetSession(s2));
        Assert.Empty(store.ReadEntries(s2));
    }

    [Fact]
    public void ListSessions_IgnoresCraftedHeaderIdAndUsesFilenameStem()
    {
        using var dir = new TempDirectory();
        string safeFile = dir.Combine("20261205T120000000Z-11223344.jsonl");
        File.WriteAllText(
            safeFile,
            "{\"type\":\"session\",\"v\":1,\"id\":\"../../etc/passwd\",\"startedAt\":\"2026-12-05T12:00:00+00:00\"}\n" +
            "{\"type\":\"entry\",\"startOffset\":\"00:00:01\",\"endOffset\":\"00:00:02\",\"recordedAt\":\"2026-12-05T12:00:02+00:00\",\"sourceText\":\"Hello\"}\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var store = new HistoryStore(dir.Path, new ManualTimeProvider());
        HistorySession session = Assert.Single(store.ListSessions());

        Assert.Equal("20261205T120000000Z-11223344", session.Id);
        Assert.Single(store.ReadEntries(session.Id));
    }

    [Fact]
    public void Privacy_ExceptionsAndToString_NeverContainTranscriptText()
    {
        const string sourceCanary = "PRIVATE_SOURCE_CANARY_847291";
        const string translationCanary = "PRIVATE_TRANSLATION_CANARY_519304";

        var entry = new HistoryEntry(
            StartOffset: TimeSpan.FromSeconds(1),
            EndOffset: TimeSpan.FromSeconds(3),
            RecordedAt: new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
            SourceText: sourceCanary,
            SourceLanguage: "en",
            TranslationText: translationCanary,
            TargetLanguage: "vi");

        string rendered = entry.ToString();
        Assert.DoesNotContain(sourceCanary, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(translationCanary, rendered, StringComparison.Ordinal);

        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());
        using HistorySessionWriter writer = store.StartSession();

        // Oversized entry rejection must never echo transcript text in the exception message.
        string hugeSource = sourceCanary + new string('a', HistoryStore.MaxLineBytes);
        InvalidOperationException sizeEx = Assert.Throws<InvalidOperationException>(() =>
            writer.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(1), hugeSource, "en", translationCanary, "vi"));
        Assert.DoesNotContain(sourceCanary, sizeEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(translationCanary, sizeEx.Message, StringComparison.Ordinal);

        // Invalid offsets must never echo transcript text in the exception message.
        ArgumentOutOfRangeException offsetEx = Assert.Throws<ArgumentOutOfRangeException>(() =>
            writer.Append(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2), sourceCanary, "en", translationCanary, "vi"));
        Assert.DoesNotContain(sourceCanary, offsetEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(translationCanary, offsetEx.Message, StringComparison.Ordinal);

        // Invalid session ID must reject path traversal cleanly.
        ArgumentException idEx = Assert.Throws<ArgumentException>(() => store.ReadEntries("../" + sourceCanary));
        Assert.DoesNotContain(sourceCanary, idEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StartSession_CalledTwiceAtSameTimestamp_GeneratesDistinctSessionIds()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        using HistorySessionWriter first = store.StartSession();
        using HistorySessionWriter second = store.StartSession();

        Assert.NotEqual(first.Session.Id, second.Session.Id);
        Assert.Equal(2, store.ListSessions().Count);
    }

    [Fact]
    public void PurgeExpiredSessions_DoesNotDeleteActiveOpenSession()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        using HistorySessionWriter active = store.StartSession(title: "Long active");
        active.Append(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), "Still recording");

        clock.Advance(TimeSpan.FromDays(40));
        int removed = store.PurgeExpiredSessions(retentionDays: 30);

        Assert.Equal(0, removed);
        Assert.True(File.Exists(dir.Combine(active.Session.Id + ".jsonl")));
    }
}
