using System.Text;
using SubFloat.Core.History;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.History;

public sealed class HistoryExporterTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static IReadOnlyList<HistoryEntry> CreateGoldenEntries() =>
    [
        new HistoryEntry(
            StartOffset: TimeSpan.FromSeconds(1),
            EndOffset: TimeSpan.FromMilliseconds(3500),
            RecordedAt: BaseTime.AddSeconds(3.5),
            SourceText: "Hello world.",
            SourceLanguage: "en",
            TranslationText: "Xin chào thế giới.",
            TargetLanguage: "vi"),
        new HistoryEntry(
            StartOffset: TimeSpan.FromMilliseconds(4250),
            EndOffset: TimeSpan.FromMilliseconds(6750),
            RecordedAt: BaseTime.AddSeconds(6.75),
            SourceText: "Check a < b & c --> d.",
            SourceLanguage: "en",
            TranslationText: null,
            TargetLanguage: "vi"),
        new HistoryEntry(
            StartOffset: TimeSpan.FromSeconds(8),
            EndOffset: TimeSpan.FromMilliseconds(11125),
            RecordedAt: BaseTime.AddSeconds(11.125),
            SourceText: "Good evening, everyone!",
            SourceLanguage: "en",
            TranslationText: "Chào buổi tối mọi người!",
            TargetLanguage: "vi"),
    ];

    /// <summary>
    /// Verifies exact UTF-8 (no BOM) and LF (\n) golden output across all 3 formats x 3 content variants.
    /// Explicitly asserts no UTF-8 BOM prefix (0xEF 0xBB 0xBF) and no CR (0x0D) bytes.
    /// </summary>
    [Theory]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Source, "export-source.srt")]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Translation, "export-translation.srt")]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Bilingual, "export-bilingual.srt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Source, "export-source.vtt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Translation, "export-translation.vtt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Bilingual, "export-bilingual.vtt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Source, "export-source.txt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Translation, "export-translation.txt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Bilingual, "export-bilingual.txt")]
    public void Export_MatchesGoldenFile_Utf8NoBomAndLfLineEndings(
        HistoryExportFormat format,
        HistoryExportContent content,
        string goldenFileName)
    {
        byte[] expectedBytes = File.ReadAllBytes(GetGoldenPath(goldenFileName));

        using var memory = new MemoryStream();
        HistoryExporter.Export(CreateGoldenEntries(), memory, format, content, TestContext.Current.CancellationToken);
        byte[] actualBytes = memory.ToArray();

        // Explicit UTF-8 no BOM & LF-only contract checks.
        Assert.False(
            actualBytes.Length >= 3 && actualBytes[0] == 0xEF && actualBytes[1] == 0xBB && actualBytes[2] == 0xBF,
            "Export output must be UTF-8 without BOM.");
        Assert.DoesNotContain((byte)'\r', actualBytes);

        string expectedText = Encoding.UTF8.GetString(expectedBytes);
        string actualText = Encoding.UTF8.GetString(actualBytes);
        Assert.Equal(expectedText, actualText);
        Assert.Equal(expectedBytes, actualBytes);
    }

    [Fact]
    public void Export_SrtAndVtt_ClampOverlappingCues()
    {
        HistoryEntry[] entries =
        [
            new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), BaseTime.AddSeconds(5), "First cue."),
            new(TimeSpan.FromSeconds(3.5), TimeSpan.FromSeconds(7), BaseTime.AddSeconds(7), "Second cue."),
            new(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8.25), BaseTime.AddSeconds(8.25), "Third cue."),
        ];

        string srt = ExportToString(entries, HistoryExportFormat.Srt, HistoryExportContent.Source);
        const string expectedSrt =
            "1\n" +
            "00:00:01,000 --> 00:00:03,500\n" +
            "First cue.\n" +
            "\n" +
            "2\n" +
            "00:00:03,500 --> 00:00:06,000\n" +
            "Second cue.\n" +
            "\n" +
            "3\n" +
            "00:00:06,000 --> 00:00:08,250\n" +
            "Third cue.\n";

        Assert.Equal(expectedSrt, srt);

        string vtt = ExportToString(entries, HistoryExportFormat.Vtt, HistoryExportContent.Source);
        const string expectedVtt =
            "WEBVTT\n" +
            "\n" +
            "00:00:01.000 --> 00:00:03.500\n" +
            "First cue.\n" +
            "\n" +
            "00:00:03.500 --> 00:00:06.000\n" +
            "Second cue.\n" +
            "\n" +
            "00:00:06.000 --> 00:00:08.250\n" +
            "Third cue.\n";

        Assert.Equal(expectedVtt, vtt);
    }

    [Fact]
    public void Export_SrtAndVtt_OutOfOrderAndNegativeTimestamps_AreMonotonicAndNeverZeroLength()
    {
        HistoryEntry[] entries =
        [
            new(TimeSpan.FromSeconds(-2), TimeSpan.FromSeconds(4), BaseTime, "Negative start."),
            new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(8), BaseTime.AddSeconds(5), "Later start."),
            new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), BaseTime.AddSeconds(6), "Out-of-order earlier start."),
            new(TimeSpan.FromHours(102) + TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(4) + TimeSpan.FromMilliseconds(56),
                TimeSpan.FromHours(102) + TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(2),
                BaseTime.AddHours(102),
                "Inverted end past 100 hours."),
        ];

        string srt = ExportToString(entries, HistoryExportFormat.Srt, HistoryExportContent.Source);
        const string expectedSrt =
            "1\n" +
            "00:00:00,000 --> 00:00:04,000\n" +
            "Negative start.\n" +
            "\n" +
            "2\n" +
            "00:00:05,000 --> 00:00:05,500\n" +
            "Later start.\n" +
            "\n" +
            "3\n" +
            "00:00:05,500 --> 00:00:06,000\n" +
            "Out-of-order earlier start.\n" +
            "\n" +
            "4\n" +
            "102:03:04,056 --> 102:03:04,556\n" +
            "Inverted end past 100 hours.\n";

        Assert.Equal(expectedSrt, srt);
    }

    [Fact]
    public void Export_SkippedEntriesInTranslationMode_DoNotClampPreviousCueOrBreakNumbering()
    {
        HistoryEntry[] entries =
        [
            new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), BaseTime.AddSeconds(5), "One", "en", "Một", "vi"),
            new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), BaseTime.AddSeconds(4), "Untranslated overlap", "en", null, "vi"),
            new(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8), BaseTime.AddSeconds(8), "Two", "en", "Hai", "vi"),
        ];

        string srt = ExportToString(entries, HistoryExportFormat.Srt, HistoryExportContent.Translation);
        const string expected =
            "1\n" +
            "00:00:01,000 --> 00:00:05,000\n" +
            "Một\n" +
            "\n" +
            "2\n" +
            "00:00:06,000 --> 00:00:08,000\n" +
            "Hai\n";

        Assert.Equal(expected, srt);
    }

    [Fact]
    public void Export_Vtt_EscapesArrowLessThanGreaterThanAndAmpersand()
    {
        HistoryEntry[] entries =
        [
            new(
                TimeSpan.FromSeconds(0),
                TimeSpan.FromSeconds(2),
                BaseTime,
                SourceText: "A & B <tag> --> next &lt;raw>",
                SourceLanguage: "en",
                TranslationText: "1 --> 2 & 3 < 4",
                TargetLanguage: "vi"),
        ];

        string vtt = ExportToString(entries, HistoryExportFormat.Vtt, HistoryExportContent.Bilingual);

        Assert.DoesNotContain("-->\n", vtt, StringComparison.Ordinal);
        string[] lines = vtt.Split('\n');
        Assert.Equal("WEBVTT", lines[0]);
        Assert.Equal("00:00:00.000 --> 00:00:02.000", lines[2]);
        Assert.Equal("A &amp; B &lt;tag&gt; --&gt; next &amp;lt;raw&gt;", lines[3]);
        Assert.Equal("1 --&gt; 2 &amp; 3 &lt; 4", lines[4]);
    }

    [Fact]
    public void Export_BlankLinesInsideEntryText_AreCollapsedSoCuesNeverSplit()
    {
        HistoryEntry[] entries =
        [
            new(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(4),
                BaseTime,
                SourceText: "Line one\r\n\r\n   \nLine two",
                SourceLanguage: "en"),
        ];

        string srt = ExportToString(entries, HistoryExportFormat.Srt, HistoryExportContent.Source);
        const string expectedSrt =
            "1\n" +
            "00:00:01,000 --> 00:00:04,000\n" +
            "Line one\n" +
            "Line two\n";

        Assert.Equal(expectedSrt, srt);

        string vtt = ExportToString(entries, HistoryExportFormat.Vtt, HistoryExportContent.Source);
        const string expectedVtt =
            "WEBVTT\n" +
            "\n" +
            "00:00:01.000 --> 00:00:04.000\n" +
            "Line one\n" +
            "Line two\n";

        Assert.Equal(expectedVtt, vtt);
    }

    [Theory]
    [InlineData(HistoryExportFormat.Srt, "")]
    [InlineData(HistoryExportFormat.Txt, "")]
    [InlineData(HistoryExportFormat.Vtt, "WEBVTT\n")]
    public void Export_EmptySequence_WritesMinimalValidDocument(HistoryExportFormat format, string expected)
    {
        string actual = ExportToString([], format, HistoryExportContent.Bilingual);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(HistoryExportFormat.Srt)]
    [InlineData(HistoryExportFormat.Vtt)]
    [InlineData(HistoryExportFormat.Txt)]
    public void Export_StreamsIncrementally_WithoutMaterializingEntireSequence(HistoryExportFormat format)
    {
        var writer = new StringWriter();
        bool sawOutputBeforeSequenceCompleted = false;

        IEnumerable<HistoryEntry> LazyEntries()
        {
            for (int i = 0; i < 5; i++)
            {
                if (i >= 2 && writer.GetStringBuilder().Length > 0)
                {
                    sawOutputBeforeSequenceCompleted = true;
                }

                yield return new HistoryEntry(
                    StartOffset: TimeSpan.FromSeconds(i * 3),
                    EndOffset: TimeSpan.FromSeconds((i * 3) + 2),
                    RecordedAt: BaseTime.AddSeconds(i * 3),
                    SourceText: $"Line {i}",
                    SourceLanguage: "en",
                    TranslationText: $"Dòng {i}",
                    TargetLanguage: "vi");
            }
        }

        HistoryExporter.Export(LazyEntries(), writer, format, HistoryExportContent.Bilingual, TestContext.Current.CancellationToken);

        Assert.True(sawOutputBeforeSequenceCompleted, $"Exporter for {format} buffered the entire sequence instead of streaming.");
    }

    [Fact]
    public void ExportToFile_WritesAtomicallyWithOwnerOnlyPermissionsOnUnix()
    {
        using var dir = new TempDirectory();
        string targetPath = dir.Combine("exported", "lesson.vtt");

        HistoryExporter.ExportToFile(CreateGoldenEntries(), targetPath, HistoryExportFormat.Vtt, HistoryExportContent.Bilingual, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(File.ReadAllBytes(GetGoldenPath("export-bilingual.vtt")), File.ReadAllBytes(targetPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(targetPath)!));

        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(targetPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    [Fact]
    public void ExportToFile_WhenCanceled_LeavesNoTempOrPartialFile()
    {
        using var dir = new TempDirectory();
        string targetPath = dir.Combine("canceled.srt");
        using var cts = new CancellationTokenSource();

        IEnumerable<HistoryEntry> CancelingEntries()
        {
            yield return new HistoryEntry(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(1), BaseTime, "First");
            cts.Cancel();
            yield return new HistoryEntry(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), BaseTime.AddSeconds(2), "Second");
        }

        Assert.Throws<OperationCanceledException>(() =>
            HistoryExporter.ExportToFile(CancelingEntries(), targetPath, HistoryExportFormat.Srt, HistoryExportContent.Source, cts.Token));

        Assert.False(File.Exists(targetPath));
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Theory]
    [InlineData(HistoryExportFormat.Srt)]
    [InlineData(HistoryExportFormat.Vtt)]
    [InlineData(HistoryExportFormat.Txt)]
    public void Export_ToTextWriterWithCrLfNewLine_AlwaysEmitsLfLineEndings(HistoryExportFormat format)
    {
        using var writer = new StringWriter { NewLine = "\r\n" };
        HistoryExporter.Export(CreateGoldenEntries(), writer, format, HistoryExportContent.Bilingual, TestContext.Current.CancellationToken);

        string output = writer.ToString();
        Assert.DoesNotContain("\r", output, StringComparison.Ordinal);
        Assert.EndsWith("\n", output, StringComparison.Ordinal);
    }

    private static string ExportToString(
        IEnumerable<HistoryEntry> entries,
        HistoryExportFormat format,
        HistoryExportContent content)
    {
        using var writer = new StringWriter();
        HistoryExporter.Export(entries, writer, format, content, TestContext.Current.CancellationToken);
        return writer.ToString();
    }

    private static string GetGoldenPath(string fileName)
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null)
        {
            string direct = Path.Combine(directory, "History", "Golden", fileName);
            if (File.Exists(direct))
            {
                return direct;
            }

            string nested = Path.Combine(directory, "tests", "SubFloat.Core.Tests", "History", "Golden", fileName);
            if (File.Exists(nested))
            {
                return nested;
            }

            directory = Path.GetDirectoryName(directory);
        }

        throw new FileNotFoundException($"Could not locate golden fixture '{fileName}'.");
    }
}
