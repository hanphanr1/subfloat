using System.Text;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Text;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Presentation;

public sealed class CaptionLineLayouterPropertyTests
{
    private static readonly string[] EnglishWords =
    [
        "hello", "world", "caption", "overlay", "streaming", "audio", "window", "stable",
        "hysteresis", "supercalifragilistic", "a", "to", "live", "translator", "precision",
    ];

    private static readonly string[] VietnameseWords =
    [
        "xin", "chào", "phụ", "đề", "trực", "tiếp", "tiếng", "Việt", "nghiêng",
        "chương", "trình", "đường", "truyền", "mượt", "mà", "không-giật-khung-hình",
    ];

    private static readonly string[] JapaneseChunks =
    [
        "今", "日", "は", "良", "い", "天", "気", "で", "す", "ね", "字", "幕", "テ", "ス", "ト", "AI",
    ];

    private static readonly string[] KoreanWords =
    [
        "안녕하세요", "실시간", "자막", "번역", "테스트", "화면", "출력", "안정화",
    ];

    [Theory]
    [InlineData(11_001, "en")]
    [InlineData(11_002, "vi")]
    [InlineData(11_003, "ja")]
    [InlineData(11_004, "ko")]
    public void Placed_committed_word_never_moves_back_across_random_monotonic_sequences(int seed, string language)
    {
        var rng = new Random(seed);
        string[] vocabulary = language switch
        {
            "vi" => VietnameseWords,
            "ja" => JapaneseChunks,
            "ko" => KoreanWords,
            _ => EnglishWords,
        };
        bool isCharLang = TextUnits.IsCharacterLanguage(language);

        for (int trial = 0; trial < 250; trial++)
        {
            int cellsPerLine = rng.Next(6, 48);
            using var layouter = new CaptionLineLayouter(cellsPerLine);

            var committedBuilder = new StringBuilder();
            var tailBuilder = new StringBuilder();
            var lineByCommittedLineId = new Dictionary<long, string>();
            var slotByLineId = new Dictionary<long, int>();
            long segmentId = 1;

            int steps = rng.Next(8, 28);
            for (int step = 0; step < steps; step++)
            {
                // Monotonically append 0..3 tokens to committed.
                int addCommitted = rng.Next(0, 4);
                for (int i = 0; i < addCommitted; i++)
                {
                    AppendToken(committedBuilder, vocabulary[rng.Next(vocabulary.Length)], isCharLang);
                }

                // Random unstable tail of 0..4 tokens.
                tailBuilder.Clear();
                int tailCount = rng.Next(0, 5);
                for (int i = 0; i < tailCount; i++)
                {
                    AppendToken(tailBuilder, vocabulary[rng.Next(vocabulary.Length)], isCharLang);
                }

                CaptionLayoutResult result = layouter.ApplyPartial(
                    segmentId,
                    committedBuilder.ToString(),
                    tailBuilder.ToString(),
                    language);

                Assert.Equal(2, result.Lines.Length);
                for (int slot = 0; slot < result.Lines.Length; slot++)
                {
                    CaptionLine line = result.Lines[slot];
                    Assert.Equal(0, line.CommittedSpan.Start);
                    Assert.Equal(line.CommittedSpan.End, line.TailSpan.Start);
                    Assert.Equal(line.Text.Length, line.TailSpan.End);

                    if (line.IsEmpty)
                    {
                        continue;
                    }

                    // Cell width bound holds whenever cellsPerLine >= 2 (wide CJK char is 2 cells).
                    Assert.True(
                        line.CellWidth <= cellsPerLine,
                        $"Trial {trial} step {step}: line '{line.Text}' width {line.CellWidth} exceeded {cellsPerLine}.");
                    Assert.Equal(TextUnits.GetCellWidth(line.Text), line.CellWidth);

                    // Once a logical line has been placed in slot 0, it must NEVER move back to slot 1.
                    if (slotByLineId.TryGetValue(line.LineId, out int previousSlot))
                    {
                        Assert.True(
                            slot <= previousSlot,
                            $"Trial {trial} step {step}: line {line.LineId} moved backward from slot {previousSlot} to slot {slot}.");
                    }

                    slotByLineId[line.LineId] = slot;

                    // Once committed text appears on a logical line, that committed prefix must never retract on that line.
                    string committedOnLine = line.CommittedText.ToString();
                    if (committedOnLine.Length > 0)
                    {
                        if (lineByCommittedLineId.TryGetValue(line.LineId, out string? previousCommitted))
                        {
                            Assert.True(
                                committedOnLine.StartsWith(previousCommitted, StringComparison.Ordinal),
                                $"Trial {trial} step {step}: committed text on line {line.LineId} retracted from '{previousCommitted}' to '{committedOnLine}'.");
                        }

                        lineByCommittedLineId[line.LineId] = committedOnLine;
                    }
                }

                // Occasionally finalise segment and start the next segment.
                if (rng.Next(0, 8) == 0 && committedBuilder.Length > 0)
                {
                    CaptionLayoutResult finalResult = layouter.ApplyFinal(segmentId, committedBuilder.ToString(), language);
                    Assert.Equal(2, finalResult.Lines.Length);
                    segmentId++;
                    committedBuilder.Clear();
                    tailBuilder.Clear();
                }
            }
        }
    }

    private static void AppendToken(StringBuilder sb, string token, bool isCharLang)
    {
        if (sb.Length > 0 && !isCharLang)
        {
            sb.Append(' ');
        }

        sb.Append(token);
    }
}
