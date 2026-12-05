using System.Text;
using SubFloat.Core.History;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.History;

/// <summary>LC-14 r1 NITs: byte-bounded size pre-checks, lone surrogates in exports, SRT markup neutralisation.</summary>
public sealed class HistoryInputHardeningTests
{
    private const long PreCheckAllocationBudgetBytes = 64 * 1024;

    private static readonly DateTimeOffset BaseTime = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData('\u0001', 900_000)] // Escaped to 6 bytes each by the JSON writer.
    [InlineData('漢', 400_000)] // 3 UTF-8 bytes each.
    public void Append_OversizedByBytes_IsRejectedBeforeSerialising(char fill, int length)
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());
        using HistorySessionWriter writer = store.StartSession();
        string path = dir.Combine(writer.Session.Id + ".jsonl");
        long lengthBefore = new FileInfo(path).Length;
        var entry = new HistoryEntry(TimeSpan.Zero, TimeSpan.FromSeconds(1), BaseTime, new string(fill, length));

        long allocated = MinimumAllocation(() => Assert.Throws<InvalidOperationException>(() => writer.Append(entry)));

        Assert.True(allocated < PreCheckAllocationBudgetBytes, $"Rejecting the entry allocated {allocated} bytes.");
        Assert.Equal(lengthBefore, new FileInfo(path).Length);
        Assert.True(writer.IsRecording);
    }

    [Fact]
    public void AppendTranslation_OversizedByBytes_IsRejectedBeforeSerialising()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());
        using HistorySessionWriter writer = store.StartSession();
        string text = new('\u0001', 900_000);

        long allocated = MinimumAllocation(() => Assert.Throws<InvalidOperationException>(() => writer.AppendTranslation("seg", text)));

        Assert.True(allocated < PreCheckAllocationBudgetBytes, $"Rejecting the patch allocated {allocated} bytes.");
    }

    [Fact]
    public void StartSession_OversizedTitleByBytes_IsRejectedBeforeCreatingAFile()
    {
        using var dir = new TempDirectory();
        string historyDir = dir.Combine("history");
        var store = new HistoryStore(historyDir, new ManualTimeProvider());
        string title = new('\u0001', 900_000);

        long allocated = MinimumAllocation(() => Assert.Throws<InvalidOperationException>(() => store.StartSession(title)));

        Assert.True(allocated < PreCheckAllocationBudgetBytes, $"Rejecting the title allocated {allocated} bytes.");
        Assert.False(Directory.Exists(historyDir));
    }

    [Fact]
    public void Append_LargeButWithinByteLimit_IsStillAccepted()
    {
        using var dir = new TempDirectory();
        var store = new HistoryStore(dir.Path, new ManualTimeProvider());

        string sessionId;
        string text = new('漢', 300_000); // About 900 KB of UTF-8, under the 1 MiB line limit.
        using (HistorySessionWriter writer = store.StartSession())
        {
            sessionId = writer.Session.Id;
            Assert.True(writer.Append(new HistoryEntry(TimeSpan.Zero, TimeSpan.FromSeconds(1), BaseTime, text)));
        }

        Assert.Equal(text, Assert.Single(store.ReadEntries(sessionId)).SourceText);
    }

    [Theory]
    [InlineData(HistoryExportFormat.Srt)]
    [InlineData(HistoryExportFormat.Vtt)]
    [InlineData(HistoryExportFormat.Txt)]
    public void Export_LoneSurrogates_AreReplacedInsteadOfThrowing(HistoryExportFormat format)
    {
        HistoryEntry[] entries =
        [
            new(TimeSpan.Zero, TimeSpan.FromSeconds(1), BaseTime, "A\uD800B 😀", "en", "\uDC00tail", "vi"),
        ];

        using var memory = new MemoryStream();
        HistoryExporter.Export(entries, memory, format, HistoryExportContent.Bilingual, TestContext.Current.CancellationToken);
        string streamed = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(memory.ToArray());

        Assert.Contains("A�B 😀", streamed, StringComparison.Ordinal);
        Assert.Contains("�tail", streamed, StringComparison.Ordinal);

        using var writer = new StringWriter();
        HistoryExporter.Export(entries, writer, format, HistoryExportContent.Bilingual, TestContext.Current.CancellationToken);
        Assert.Equal(streamed, writer.ToString());
    }

    [Fact]
    public void ExportToFile_LoneSurrogate_DoesNotThrow()
    {
        using var dir = new TempDirectory();
        string target = dir.Combine("out.srt");
        HistoryEntry[] entries = [new(TimeSpan.Zero, TimeSpan.FromSeconds(1), BaseTime, "x\uDBFF")];

        HistoryExporter.ExportToFile(entries, target, HistoryExportFormat.Srt, HistoryExportContent.Source, TestContext.Current.CancellationToken);

        Assert.Equal("1\n00:00:00,000 --> 00:00:01,000\nx�\n", File.ReadAllText(target, Encoding.UTF8));
    }

    [Fact]
    public void Export_Srt_NeutralisesArrowsAndMarkupTags()
    {
        HistoryEntry[] entries =
        [
            new(TimeSpan.Zero, TimeSpan.FromSeconds(2), BaseTime, "<i>italic</i> & <font color=red>x</font> --> next", "en", "1 --> 2 < 3 > 0", "vi"),
        ];

        using var writer = new StringWriter();
        HistoryExporter.Export(entries, writer, HistoryExportFormat.Srt, HistoryExportContent.Bilingual, TestContext.Current.CancellationToken);
        string srt = writer.ToString();

        Assert.Equal(
            "1\n" +
            "00:00:00,000 --> 00:00:02,000\n" +
            "＜i＞italic＜/i＞ & ＜font color=red＞x＜/font＞ --＞ next\n" +
            "1 --＞ 2 ＜ 3 ＞ 0\n",
            srt);
        Assert.Single(srt.Split('\n'), line => line.Contains("-->", StringComparison.Ordinal));
    }

    [Fact]
    public void Export_Txt_KeepsAngleBracketsVerbatim()
    {
        HistoryEntry[] entries = [new(TimeSpan.Zero, TimeSpan.FromSeconds(2), BaseTime, "a < b --> c")];

        using var writer = new StringWriter();
        HistoryExporter.Export(entries, writer, HistoryExportFormat.Txt, HistoryExportContent.Source, TestContext.Current.CancellationToken);

        Assert.Equal("[00:00:00] a < b --> c\n", writer.ToString());
    }

    /// <summary>Runs <paramref name="action"/> several times after a warm-up and returns the smallest allocation seen.</summary>
    private static long MinimumAllocation(Action action)
    {
        action();
        action();
        long minimum = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return minimum;
    }
}
