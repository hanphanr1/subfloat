using System.Globalization;
using System.Text;
using SubFloat.Core.History;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.History;

/// <summary>MINOR-2 (LC-14 r1): optional segment ids and append-only late translation patches merged at read time.</summary>
public sealed class HistoryTranslationPatchTests
{
    [Fact]
    public void LateTranslationPatch_IsMergedAtReadTime_AndAppearsInExport()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider();
        var store = new HistoryStore(dir.Path, clock);

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession(sourceLanguage: "en", targetLanguage: "vi"))
        {
            sessionId = writer.Session.Id;
            writer.Append(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "Hello.", "en", segmentId: "seg-1");
            writer.Append(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "Bye.", "en", "Tạm biệt.", "vi", segmentId: "seg-2");

            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.True(writer.AppendTranslation("seg-1", "Xin chào.", "vi"));
        }

        HistoryEntry[] entries = [.. store.ReadEntries(sessionId)];
        Assert.Equal(2, entries.Length);
        Assert.Equal("seg-1", entries[0].SegmentId);
        Assert.Equal("Hello.", entries[0].SourceText);
        Assert.Equal("Xin chào.", entries[0].TranslationText);
        Assert.Equal("vi", entries[0].TargetLanguage);
        Assert.Equal("seg-2", entries[1].SegmentId);
        Assert.Equal("Tạm biệt.", entries[1].TranslationText);

        using var output = new StringWriter();
        HistoryExporter.Export(store.ReadEntries(sessionId), output, HistoryExportFormat.Srt, HistoryExportContent.Bilingual, TestContext.Current.CancellationToken);
        Assert.Equal(
            "1\n00:00:01,000 --> 00:00:03,000\nHello.\nXin chào.\n\n2\n00:00:04,000 --> 00:00:06,000\nBye.\nTạm biệt.\n",
            output.ToString());

        // The file stays append-only: the original entry line is untouched and the patch is its own record.
        string[] lines = File.ReadAllLines(dir.Combine(sessionId + ".jsonl"));
        Assert.Equal(4, lines.Length);
        Assert.DoesNotContain("Xin chào", lines[1], StringComparison.Ordinal);
        Assert.Contains("\"type\":\"translation\"", lines[3], StringComparison.Ordinal);
        Assert.Contains("\"segmentId\":\"seg-1\"", lines[3], StringComparison.Ordinal);
    }

    [Fact]
    public void SegmentId_RoundTrips_AndIsOmittedFromJsonWhenAbsent()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());

        string sessionId;
        HistoryEntry withId;
        HistoryEntry withoutId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            withId = writer.Append(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "One", segmentId: "abc-123");
            withoutId = writer.Append(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4), "Two");
        }

        Assert.Equal([withId, withoutId], store.ReadEntries(sessionId));
        Assert.Null(withoutId.SegmentId);

        string[] lines = File.ReadAllLines(dir.Combine(sessionId + ".jsonl"));
        Assert.Contains("\"segmentId\":\"abc-123\"", lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("segmentId", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public void OldFormatFile_AndUnknownRecordTypes_StillRead()
    {
        using var dir = new TempDirectory();
        const string sessionId = "20261205T120000000Z-0a0b0c0d";
        File.WriteAllText(
            dir.Combine(sessionId + ".jsonl"),
            "{\"type\":\"session\",\"v\":1,\"id\":\"" + sessionId + "\",\"startedAt\":\"2026-12-05T12:00:00+00:00\"}\n" +
            "{\"type\":\"entry\",\"startOffset\":\"00:00:01\",\"endOffset\":\"00:00:02\",\"recordedAt\":\"2026-12-05T12:00:02+00:00\",\"sourceText\":\"Legacy one\",\"translationText\":\"Cũ một\"}\n" +
            "{\"type\":\"future-kind\",\"segmentId\":\"x\",\"payload\":[1,2,3]}\n" +
            "{\"type\":\"translation\"}\n" +
            "{\"type\":\"entry\",\"startOffset\":\"00:00:03\",\"endOffset\":\"00:00:04\",\"recordedAt\":\"2026-12-05T12:00:04+00:00\",\"sourceText\":\"Legacy two\"}\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var store = new HistoryStore(dir.Path, new ManualTimeProvider());
        var statistics = new HistoryReadStatistics();
        HistoryEntry[] entries = [.. store.ReadEntries(sessionId, statistics)];

        Assert.Equal(2, entries.Length);
        Assert.Equal("Legacy one", entries[0].SourceText);
        Assert.Equal("Cũ một", entries[0].TranslationText);
        Assert.Null(entries[0].SegmentId);
        Assert.Equal("Legacy two", entries[1].SourceText);
        Assert.Null(entries[1].TranslationText);

        // A malformed patch without a segment id is ignored and counted like any unmatched patch.
        Assert.Equal(1, statistics.IgnoredTranslationPatches);
    }

    [Fact]
    public void PatchForUnknownSegmentId_IsIgnoredAndCounted()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            Assert.True(writer.AppendTranslation("seg-early", "Before its entry", "vi"));
            writer.Append(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Only entry", segmentId: "seg-early");
            Assert.True(writer.AppendTranslation("seg-missing", "Nobody", "vi"));
        }

        var statistics = new HistoryReadStatistics();
        HistoryEntry entry = Assert.Single(store.ReadEntries(sessionId, statistics));

        Assert.Null(entry.TranslationText);
        Assert.Equal(2, statistics.IgnoredTranslationPatches);
    }

    [Fact]
    public void PatchForEntryOutsideBoundedWindow_IsIgnoredAndCounted()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());
        int count = HistoryStore.ReadWindowEntries + 10;

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            for (int i = 0; i < count; i++)
            {
                writer.Append(TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + 0.5), "Line " + Id(i), segmentId: Id(i));
            }

            Assert.True(writer.AppendTranslation(Id(0), "Too late", "vi"));
            Assert.True(writer.AppendTranslation(Id(count - 1), "In time", "vi"));
        }

        var statistics = new HistoryReadStatistics();
        HistoryEntry[] entries = [.. store.ReadEntries(sessionId, statistics)];

        Assert.Equal(count, entries.Length);
        Assert.Null(entries[0].TranslationText);
        Assert.Equal("In time", entries[^1].TranslationText);
        Assert.Equal(1, statistics.IgnoredTranslationPatches);

        static string Id(int i) => "seg-" + i.ToString(CultureInfo.InvariantCulture);
    }

    [Fact]
    public void LatestPatchWins_AndMissingTargetLanguageKeepsEntryValue()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            writer.Append(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Source", "en", null, "vi", segmentId: "s");
            Assert.True(writer.AppendTranslation("s", "First draft"));
            Assert.True(writer.AppendTranslation("s", "Final"));
        }

        HistoryEntry entry = Assert.Single(store.ReadEntries(sessionId));
        Assert.Equal("Final", entry.TranslationText);
        Assert.Equal("vi", entry.TargetLanguage);
    }

    [Fact]
    public void AppendTranslation_ValidatesSegmentIdAndText()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());
        using HistorySessionWriter writer = store.StartSession();

        Assert.ThrowsAny<ArgumentException>(() => writer.AppendTranslation("", "Text"));
        Assert.ThrowsAny<ArgumentException>(() => writer.AppendTranslation("   ", "Text"));
        Assert.ThrowsAny<ArgumentException>(() => writer.AppendTranslation(new string('s', HistoryStore.MaxSegmentIdLength + 1), "Text"));
        Assert.ThrowsAny<ArgumentException>(() => writer.AppendTranslation("ok", null!));
        Assert.ThrowsAny<ArgumentException>(() =>
            writer.Append(TimeSpan.Zero, TimeSpan.FromSeconds(1), "Text", segmentId: new string('s', HistoryStore.MaxSegmentIdLength + 1)));
    }

    [Fact]
    public void AppendTranslation_WhenHistoryDisabled_WritesNothing()
    {
        using var root = new TempDirectory();
        string historyDir = root.Combine("history");
        var store = new HistoryStore(historyDir, new ManualTimeProvider(), enabled: false);

        using HistorySessionWriter writer = store.StartSession();
        Assert.False(writer.AppendTranslation("seg", "Private"));
        Assert.False(Directory.Exists(historyDir));
    }

    [Fact]
    public void ToString_DoesNotLeakPatchedTranslation()
    {
        var entry = new HistoryEntry(TimeSpan.Zero, TimeSpan.FromSeconds(1), DateTimeOffset.UnixEpoch, "SOURCE_CANARY", SegmentId: "seg-7") with
        {
            TranslationText = "TRANSLATION_CANARY",
        };

        string rendered = entry.ToString();
        Assert.DoesNotContain("SOURCE_CANARY", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("TRANSLATION_CANARY", rendered, StringComparison.Ordinal);
        Assert.Contains("seg-7", rendered, StringComparison.Ordinal);
    }
}
