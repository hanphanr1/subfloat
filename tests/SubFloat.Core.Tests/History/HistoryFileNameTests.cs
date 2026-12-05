using SubFloat.Core.History;
using Xunit;

namespace SubFloat.Core.Tests.History;

public sealed class HistoryFileNameTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    [InlineData("./..")]
    [InlineData("///\\\\\\")]
    public void Sanitize_BlankOrOnlySeparators_ReturnsFallback(string? raw)
    {
        string result = HistoryFileName.Sanitize(raw);

        Assert.Equal("transcript", result);
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..\\..\\Windows\\System32\\cmd.exe")]
    [InlineData("C:\\Data\\demo\\secret.txt")]
    [InlineData("foo/bar\\baz:stream")]
    [InlineData("safe..name..here")]
    public void Sanitize_PathTraversalAndSeparators_AreNeutralized(string raw)
    {
        string result = HistoryFileName.Sanitize(raw);

        Assert.False(string.IsNullOrWhiteSpace(result));
        Assert.DoesNotContain("/", result, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", result, StringComparison.Ordinal);
        Assert.DoesNotContain("..", result, StringComparison.Ordinal);
        Assert.DoesNotContain(":", result, StringComparison.Ordinal);
        Assert.False(result.EndsWith('.'));
        Assert.False(result.EndsWith(' '));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("COM0")]
    [InlineData("COM1")]
    [InlineData("COM9")]
    [InlineData("LPT0")]
    [InlineData("LPT1")]
    [InlineData("LPT9")]
    [InlineData("COM\u00B9")]
    [InlineData("COM\u00B2")]
    [InlineData("COM\u00B3")]
    [InlineData("LPT\u00B9")]
    [InlineData("LPT\u00B2")]
    [InlineData("LPT\u00B3")]
    [InlineData("CON.srt")]
    [InlineData("nul.anything.txt")]
    [InlineData("aux   ")]
    public void Sanitize_ReservedWindowsDeviceNames_ArePrefixed(string raw)
    {
        string result = HistoryFileName.Sanitize(raw);

        Assert.StartsWith("_", result, StringComparison.Ordinal);
        Assert.False(result.EndsWith('.'));
        Assert.False(result.EndsWith(' '));
    }

    [Fact]
    public void Sanitize_TrailingDotsSpacesAndControlCharacters_AreRemoved()
    {
        string raw = "  hello\0world\x1F\u202Etest...   ";
        string result = HistoryFileName.Sanitize(raw);

        Assert.DoesNotContain("\0", result, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1F", result, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", result, StringComparison.Ordinal);
        Assert.False(result.EndsWith('.'));
        Assert.False(result.EndsWith(' '));
    }

    [Fact]
    public void Sanitize_EnforcesMaxLength_WithoutSplittingSurrogatePairs()
    {
        // Each astral character is 2 UTF-16 code units (a surrogate pair).
        string input = string.Concat(Enumerable.Repeat("\U0001F4AC", 20));
        string result = HistoryFileName.Sanitize(input, maxLength: 15);

        Assert.True(result.Length <= 15);
        Assert.False(char.IsHighSurrogate(result[^1]));
        Assert.Equal(14, result.Length);
    }

    [Fact]
    public void Sanitize_ReservedNameAtTightMaxLength_RemainsNonReservedAndWithinLimit()
    {
        string result = HistoryFileName.Sanitize("CON", maxLength: 3);

        Assert.True(result.Length <= 3);
        Assert.NotEqual("CON", result, StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith("_", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Source, ".srt")]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Translation, ".srt")]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Bilingual, ".srt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Source, ".vtt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Translation, ".vtt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Bilingual, ".vtt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Source, ".txt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Translation, ".txt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Bilingual, ".txt")]
    public void SuggestExportFileName_ProducesSafeFileNameWithExpectedExtension(
        HistoryExportFormat format,
        HistoryExportContent content,
        string expectedExtension)
    {
        var session = new HistorySession(
            Id: "20261205T123045000Z-a1b2c3d4",
            StartedAt: new DateTimeOffset(2026, 12, 5, 12, 30, 45, TimeSpan.Zero),
            Title: "../../CON: Bài giảng tiếng Việt?*",
            SourceLanguage: "en",
            TargetLanguage: "vi");

        string fileName = HistoryFileName.SuggestExportFileName(session, format, content);

        Assert.EndsWith(expectedExtension, fileName, StringComparison.Ordinal);
        Assert.DoesNotContain("/", fileName, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", fileName, StringComparison.Ordinal);
        Assert.DoesNotContain("..", fileName, StringComparison.Ordinal);
        Assert.DoesNotContain(":", fileName, StringComparison.Ordinal);
        Assert.DoesNotContain("?", fileName, StringComparison.Ordinal);
        Assert.DoesNotContain("*", fileName, StringComparison.Ordinal);
        string stem = Path.GetFileNameWithoutExtension(fileName);
        Assert.True(stem.Length <= HistoryFileName.DefaultMaxBaseNameLength);
    }

    [Theory]
    [InlineData("20261205T123045000Z-a1b2c3d4", true)]
    [InlineData("session_01", true)]
    [InlineData("abc-123", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("../escape", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("session.jsonl", false)]
    [InlineData("CON", false)]
    [InlineData("nul", false)]
    [InlineData("COM1", false)]
    [InlineData("LPT9", false)]
    [InlineData("has space", false)]
    public void IsValidSessionId_ValidatesStrictly(string? sessionId, bool expected)
    {
        Assert.Equal(expected, HistoryFileName.IsValidSessionId(sessionId));
    }

    [Fact]
    public void IsValidSessionId_RejectsOversizedIdentifier()
    {
        string tooLong = new('a', HistoryFileName.MaxSessionIdLength + 1);
        Assert.False(HistoryFileName.IsValidSessionId(tooLong));
    }
}
