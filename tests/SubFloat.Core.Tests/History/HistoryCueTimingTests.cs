using System.Globalization;
using SubFloat.Core.History;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.History;

/// <summary>MINOR-1 (LC-14 r1): exported cues are never zero-length, negative, or hidden by out-of-order entries.</summary>
public sealed class HistoryCueTimingTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MinimumCueDuration_IsHalfASecond()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(500), HistoryExporter.MinimumCueDuration);
    }

    [Fact]
    public void Export_SameStartEntries_KeepBothCuesVisibleWithoutOverlap()
    {
        HistoryEntry[] entries =
        [
            Entry(1, 3, "First"),
            Entry(1, 3, "Second"),
            Entry(5, 6, "Third"),
        ];

        string srt = Export(entries, HistoryExportFormat.Srt);
        const string expected =
            "1\n" +
            "00:00:01,000 --> 00:00:01,500\n" +
            "First\n" +
            "\n" +
            "2\n" +
            "00:00:01,500 --> 00:00:03,000\n" +
            "Second\n" +
            "\n" +
            "3\n" +
            "00:00:05,000 --> 00:00:06,000\n" +
            "Third\n";

        Assert.Equal(expected, srt);
    }

    [Fact]
    public void Export_StartEqualsEnd_IsExtendedToMinimumDuration()
    {
        HistoryEntry[] entries =
        [
            Entry(2, 2, "Instant"),
            Entry(10, 10, "Last instant"),
        ];

        string vtt = Export(entries, HistoryExportFormat.Vtt);
        const string expected =
            "WEBVTT\n" +
            "\n" +
            "00:00:02.000 --> 00:00:02.500\n" +
            "Instant\n" +
            "\n" +
            "00:00:10.000 --> 00:00:10.500\n" +
            "Last instant\n";

        Assert.Equal(expected, vtt);
    }

    [Fact]
    public void Export_ShortCueFollowedClosely_DelaysNextCueInsteadOfOverlapping()
    {
        HistoryEntry[] entries =
        [
            Entry(2, 2.1, "Yes."),
            Entry(2.3, 4, "Next sentence."),
        ];

        string srt = Export(entries, HistoryExportFormat.Srt);
        const string expected =
            "1\n" +
            "00:00:02,000 --> 00:00:02,500\n" +
            "Yes.\n" +
            "\n" +
            "2\n" +
            "00:00:02,500 --> 00:00:04,000\n" +
            "Next sentence.\n";

        Assert.Equal(expected, srt);
    }

    [Fact]
    public void Export_ShortCueWithRoomBeforeNextCue_IsExtendedOnlyToMinimum()
    {
        HistoryEntry[] entries =
        [
            Entry(2, 2.1, "Yes."),
            Entry(5, 6, "Later."),
        ];

        string srt = Export(entries, HistoryExportFormat.Srt);

        Assert.Contains("00:00:02,000 --> 00:00:02,500\n", srt, StringComparison.Ordinal);
        Assert.Contains("00:00:05,000 --> 00:00:06,000\n", srt, StringComparison.Ordinal);
    }

    [Fact]
    public void Export_DirectOutOfOrderReviewExample_NeverDropsACue()
    {
        // Review repro [4-6 s, 1-3 s, 7-9 s] passed straight to the exporter (no store re-ordering).
        HistoryEntry[] entries =
        [
            Entry(4, 6, "Four"),
            Entry(1, 3, "One"),
            Entry(7, 9, "Seven"),
        ];

        string srt = Export(entries, HistoryExportFormat.Srt);
        const string expected =
            "1\n" +
            "00:00:04,000 --> 00:00:04,500\n" +
            "Four\n" +
            "\n" +
            "2\n" +
            "00:00:04,500 --> 00:00:05,000\n" +
            "One\n" +
            "\n" +
            "3\n" +
            "00:00:07,000 --> 00:00:09,000\n" +
            "Seven\n";

        Assert.Equal(expected, srt);
    }

    [Fact]
    public void StoreReadThenExport_OutOfOrderReviewExample_IsSortedByStart()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            writer.Append(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "Four");
            writer.Append(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "One");
            writer.Append(TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(9), "Seven");
        }

        Assert.Equal(["One", "Four", "Seven"], store.ReadEntries(sessionId).Select(e => e.SourceText));

        string vtt = Export(store.ReadEntries(sessionId), HistoryExportFormat.Vtt);
        const string expected =
            "WEBVTT\n" +
            "\n" +
            "00:00:01.000 --> 00:00:03.000\n" +
            "One\n" +
            "\n" +
            "00:00:04.000 --> 00:00:06.000\n" +
            "Four\n" +
            "\n" +
            "00:00:07.000 --> 00:00:09.000\n" +
            "Seven\n";

        Assert.Equal(expected, vtt);
    }

    [Fact]
    public void StoreRead_SameStartEntries_KeepAppendOrder()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            writer.Append(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6), "C");
            writer.Append(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), "A");
            writer.Append(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "B");
            writer.Append(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(7), "D");
        }

        Assert.Equal(["A", "B", "C", "D"], store.ReadEntries(sessionId).Select(e => e.SourceText));
    }

    [Fact]
    public void StoreRead_ReorderingIsBoundedAndNeverDropsEntries()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());
        int lines = HistoryStore.ReadWindowEntries + 44;

        string sessionId;
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;

            // One entry far in the future first (sorted to the end), then an in-order run that overflows the read
            // window, then a very late entry whose start lies before everything still in the window.
            writer.Append(TimeSpan.FromHours(1), TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1), "Future");
            for (int i = 0; i < lines; i++)
            {
                writer.Append(TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + 0.5), Text(i));
            }

            writer.Append(TimeSpan.FromSeconds(0.1), TimeSpan.FromSeconds(0.4), "Late");
        }

        string[] read = [.. store.ReadEntries(sessionId).Select(e => e.SourceText)];

        // Lines that left the bounded window before "Late" arrived are not re-ordered; "Late" is still returned.
        int evictedBeforeLate = lines + 1 - HistoryStore.ReadWindowEntries;
        string[] expected =
        [
            .. Enumerable.Range(0, evictedBeforeLate).Select(Text),
            "Late",
            .. Enumerable.Range(evictedBeforeLate, lines - evictedBeforeLate).Select(Text),
            "Future",
        ];
        Assert.Equal(expected, read);

        static string Text(int i) => "Line " + i.ToString(CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(HistoryExportFormat.Srt)]
    [InlineData(HistoryExportFormat.Vtt)]
    public void Export_RandomisedEntries_AlwaysProduceMonotonicNonOverlappingCuesOfMinimumLength(HistoryExportFormat format)
    {
        var random = new Random(20261205);
        for (int round = 0; round < 50; round++)
        {
            int count = random.Next(1, 40);
            var entries = new List<HistoryEntry>(count);
            for (int i = 0; i < count; i++)
            {
                // Coarse 250 ms grid makes ties, zero-length, and out-of-order entries frequent.
                double start = random.Next(0, 40) * 0.25;
                double length = random.Next(0, 6) * 0.25;
                entries.Add(Entry(start, start + length, "Cue " + i.ToString(CultureInfo.InvariantCulture)));
            }

            string output = Export(entries, format);
            List<(long Start, long End)> cues = ParseCueTimes(output);

            Assert.Equal(count, cues.Count);
            long previousEnd = 0;
            foreach ((long start, long end) in cues)
            {
                Assert.True(end - start >= 500, $"Cue {start}->{end} shorter than the minimum (round {round}).");
                Assert.True(start >= previousEnd, $"Cue starting {start} overlaps previous end {previousEnd} (round {round}).");
                previousEnd = end;
            }
        }
    }

    private static HistoryEntry Entry(double startSeconds, double endSeconds, string text) =>
        new(TimeSpan.FromSeconds(startSeconds), TimeSpan.FromSeconds(endSeconds), BaseTime, text);

    private static string Export(IEnumerable<HistoryEntry> entries, HistoryExportFormat format)
    {
        using var writer = new StringWriter();
        HistoryExporter.Export(entries, writer, format, HistoryExportContent.Source, TestContext.Current.CancellationToken);
        return writer.ToString();
    }

    private static List<(long Start, long End)> ParseCueTimes(string output)
    {
        var cues = new List<(long, long)>();
        foreach (string line in output.Split('\n'))
        {
            int arrow = line.IndexOf(" --> ", StringComparison.Ordinal);
            if (arrow < 0)
            {
                continue;
            }

            cues.Add((ParseTimestamp(line[..arrow]), ParseTimestamp(line[(arrow + 5)..])));
        }

        return cues;
    }

    private static long ParseTimestamp(string stamp)
    {
        string[] parts = stamp.Replace(',', '.').Split(':', '.');
        return (long.Parse(parts[0], CultureInfo.InvariantCulture) * 3_600_000)
            + (long.Parse(parts[1], CultureInfo.InvariantCulture) * 60_000)
            + (long.Parse(parts[2], CultureInfo.InvariantCulture) * 1_000)
            + long.Parse(parts[3], CultureInfo.InvariantCulture);
    }
}
