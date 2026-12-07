using System.Text;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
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
            var clock = new ManualTimeProvider();
            using var presenter = new CaptionPresenter(
                new CaptionPresenterOptions
                {
                    Mode = CaptionMode.Source,
                    CellsPerLine = cellsPerLine,
                    TargetLanguage = "fr",
                    MinDisplayDuration = TimeSpan.Zero,
                },
                clock);

            var committedBuilder = new StringBuilder();
            var tailBuilder = new StringBuilder();
            var lineByCommittedLineId = new Dictionary<long, string>();
            var slotByLineId = new Dictionary<long, int>();
            long segmentId = 1;
            bool hasEmittedText = false;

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

                string committed = committedBuilder.ToString();
                string tail = tailBuilder.ToString();
                if (committed.Length > 0 || tail.Length > 0)
                {
                    hasEmittedText = true;
                }

                CaptionPresentationSnapshot result = presenter.UpdatePartial(
                    new CaptionPartialUpdate(segmentId, committed, tail, language)).Snapshot;

                Assert.Equal(2, result.SourceLines.Length);
                if (hasEmittedText)
                {
                    Assert.True(result.HasVisibleText, $"Trial {trial} step {step}: output went blank.");
                }

                for (int slot = 0; slot < result.SourceLines.Length; slot++)
                {
                    CaptionLine line = result.SourceLines[slot];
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
                    CaptionPresentationSnapshot finalResult = presenter.ApplyFinal(
                        new CaptionFinalUpdate(segmentId, committedBuilder.ToString(), TimeSpan.Zero, TimeSpan.FromSeconds(1), language)).Snapshot;
                    Assert.Equal(2, finalResult.SourceLines.Length);
                    Assert.True(finalResult.HasVisibleText);
                    segmentId++;
                    committedBuilder.Clear();
                    tailBuilder.Clear();
                }
            }
        }
    }

    [Theory]
    [InlineData(21_001, "en", 0)]
    [InlineData(21_002, "vi", 0)]
    [InlineData(21_003, "ja", 0)]
    [InlineData(21_004, "ko", 0)]
    [InlineData(21_005, "en", 1_200)]
    [InlineData(21_006, "vi", 1_200)]
    public void Presenter_never_blanks_and_keeps_placed_words_stable_across_shortening_scrolls_resize_and_mode_switches(
        int seed,
        string language,
        int minDisplayMs)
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
        CaptionMode[] modes = [CaptionMode.Source, CaptionMode.Dual, CaptionMode.Translation];

        for (int trial = 0; trial < 80; trial++)
        {
            int cellsPerLine = rng.Next(8, 36);
            var clock = new ManualTimeProvider();
            using var presenter = new CaptionPresenter(
                new CaptionPresenterOptions
                {
                    Mode = CaptionMode.Dual,
                    CellsPerLine = cellsPerLine,
                    TargetLanguage = "fr",
                    MinDisplayDuration = TimeSpan.FromMilliseconds(minDisplayMs),
                },
                clock);

            var committedBuilder = new StringBuilder();
            var tailBuilder = new StringBuilder();
            var committedPrefixByLineId = new Dictionary<long, string>();
            var lineIdByUniqueWord = new Dictionary<string, long>(StringComparer.Ordinal);
            var slotByLineId = new Dictionary<long, int>();
            long segmentId = 1;
            int uniqueWordSeq = 0;
            bool hasEmittedSourceText = false;
            int steps = rng.Next(12, 32);

            for (int step = 0; step < steps; step++)
            {
                // Advance time moderately (< 2.5 s expiry) so captions stay alive while exercising min-display holds.
                if (rng.Next(0, 3) == 0 && hasEmittedSourceText)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(rng.Next(50, 450)));
                }

                // Occasionally switch mode and verify slot counts and non-blank invariant.
                if (rng.Next(0, 9) == 0)
                {
                    CaptionMode nextMode = modes[rng.Next(modes.Length)];
                    CaptionPresentationSnapshot switched = presenter.SetMode(nextMode);
                    AssertModeSlotCounts(switched);
                    if (hasEmittedSourceText && nextMode != CaptionMode.Translation)
                    {
                        Assert.True(switched.HasVisibleText, $"Trial {trial} step {step}: blank after switching to {nextMode}.");
                    }

                    // Switch back to Source or Dual so source invariants remain observable.
                    if (nextMode == CaptionMode.Translation)
                    {
                        switched = presenter.SetMode(rng.Next(0, 2) == 0 ? CaptionMode.Source : CaptionMode.Dual);
                        AssertModeSlotCounts(switched);
                    }
                }

                // Occasionally resize width (resets per-word line tracking since resize intentionally re-wraps).
                if (rng.Next(0, 14) == 0)
                {
                    cellsPerLine = rng.Next(8, 40);
                    CaptionPresentationSnapshot resized = presenter.SetCellsPerLine(cellsPerLine);
                    committedPrefixByLineId.Clear();
                    lineIdByUniqueWord.Clear();
                    slotByLineId.Clear();
                    if (hasEmittedSourceText && resized.Mode != CaptionMode.Translation)
                    {
                        Assert.True(resized.HasVisibleText, $"Trial {trial} step {step}: blank after resize to {cellsPerLine}.");
                    }
                }

                // Monotonically append 0..2 committed tokens (tag non-char-lang words with unique sequence IDs when they fit so every word's line is tracked without ambiguity).
                int addCommitted = step == 0 ? 1 : rng.Next(0, 3);
                for (int i = 0; i < addCommitted; i++)
                {
                    string token = vocabulary[rng.Next(vocabulary.Length)];
                    if (!isCharLang)
                    {
                        string tagged = $"w{++uniqueWordSeq}#{token}";
                        if (TextUnits.GetCellWidth(tagged) <= cellsPerLine)
                        {
                            token = tagged;
                        }
                    }

                    AppendToken(committedBuilder, token, isCharLang);
                }

                // Generate tail: mix of long speculative bursts (forcing scroll) and sudden shortening to 0..1 tokens.
                tailBuilder.Clear();
                int tailRoll = rng.Next(0, 10);
                int tailCount = tailRoll switch
                {
                    0 or 1 or 2 => 0, // sharp retraction to empty tail
                    3 => rng.Next(6, 12), // long speculative burst that triggers scroll
                    _ => rng.Next(1, 4),
                };

                for (int i = 0; i < tailCount; i++)
                {
                    AppendToken(tailBuilder, vocabulary[rng.Next(vocabulary.Length)], isCharLang);
                }

                string committed = committedBuilder.ToString();
                string tail = tailBuilder.ToString();
                if (committed.Length > 0 || tail.Length > 0)
                {
                    hasEmittedSourceText = true;
                }

                CaptionPresentationSnapshot snap = presenter.UpdatePartial(
                    new CaptionPartialUpdate(segmentId, committed, tail, language)).Snapshot;

                AssertModeSlotCounts(snap);
                if (hasEmittedSourceText && snap.Mode != CaptionMode.Translation)
                {
                    Assert.True(
                        snap.HasVisibleText,
                        $"Trial {trial} step {step} (seed {seed}): output went blank with committed='{committed}' tail='{tail}'.");
                }

                AssertSourceLineInvariants(
                    snap.SourceLines,
                    cellsPerLine,
                    trial,
                    step,
                    committedPrefixByLineId,
                    slotByLineId,
                    lineIdByUniqueWord,
                    isCharLang);

                // Occasionally finalise segment and start next.
                if (rng.Next(0, 7) == 0 && committedBuilder.Length > 0)
                {
                    CaptionPresentationSnapshot finalSnap = presenter.ApplyFinal(
                        new CaptionFinalUpdate(
                            segmentId,
                            committedBuilder.ToString(),
                            TimeSpan.Zero,
                            TimeSpan.FromSeconds(1),
                            language)).Snapshot;

                    AssertModeSlotCounts(finalSnap);
                    if (finalSnap.Mode != CaptionMode.Translation)
                    {
                        Assert.True(finalSnap.HasVisibleText, $"Trial {trial} step {step}: blank after final.");
                    }

                    AssertSourceLineInvariants(
                        finalSnap.SourceLines,
                        cellsPerLine,
                        trial,
                        step,
                        committedPrefixByLineId,
                        slotByLineId,
                        lineIdByUniqueWord,
                        isCharLang);

                    segmentId++;
                    committedBuilder.Clear();
                    tailBuilder.Clear();
                }
            }
        }
    }

    [Theory]
    [InlineData(31_001, CaptionMode.Dual, 0)]
    [InlineData(31_002, CaptionMode.Dual, 1_200)]
    [InlineData(31_003, CaptionMode.Translation, 0)]
    [InlineData(31_004, CaptionMode.Translation, 1_200)]
    public void Out_of_order_translations_and_narrow_long_finals_preserve_invariants_in_dual_and_translation_modes(
        int seed,
        CaptionMode initialMode,
        int minDisplayMs)
    {
        var rng = new Random(seed);

        for (int trial = 0; trial < 80; trial++)
        {
            int cellsPerLine = rng.Next(6, 28);
            var clock = new ManualTimeProvider();
            using var presenter = new CaptionPresenter(
                new CaptionPresenterOptions
                {
                    Mode = initialMode,
                    CellsPerLine = cellsPerLine,
                    TargetLanguage = "vi",
                    MinDisplayDuration = TimeSpan.FromMilliseconds(minDisplayMs),
                },
                clock);

            var committedTranslationPrefixByLineId = new Dictionary<long, string>();
            var translationSlotByLineId = new Dictionary<long, int>();
            var translationLineIdByUniqueWord = new Dictionary<string, long>(StringComparer.Ordinal);
            var finalizedTranslations = new HashSet<long>();
            var shownTranslations = new HashSet<long>();
            long highestTranslatedSegId = 0;
            long segmentId = 1;
            int wordSeq = 0;
            bool hasDisplayedTranslation = false;

            int steps = rng.Next(14, 34);
            for (int step = 0; step < steps; step++)
            {
                if (rng.Next(0, 3) == 0 && hasDisplayedTranslation)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(rng.Next(50, 300)));
                    if (presenter.CurrentSnapshot.TranslationTransition == CaptionTrackTransition.Expired)
                    {
                        hasDisplayedTranslation = false;
                        committedTranslationPrefixByLineId.Clear();
                        translationSlotByLineId.Clear();
                        translationLineIdByUniqueWord.Clear();
                    }
                }

                // Emit a source partial or (occasionally long) final so segments are live on screen.
                if (step == 0 || rng.Next(0, 2) == 0)
                {
                    bool sendLongFinal = rng.Next(0, 6) == 0;
                    int tokenCount = sendLongFinal ? rng.Next(12, 24) : rng.Next(1, 5);
                    var sb = new StringBuilder();
                    for (int i = 0; i < tokenCount; i++)
                    {
                        AppendToken(sb, EnglishWords[rng.Next(EnglishWords.Length)], isCharLang: false);
                    }

                    CaptionPresentationSnapshot srcSnap = sendLongFinal || rng.Next(0, 2) == 0
                        ? presenter.ApplyFinal(new CaptionFinalUpdate(segmentId, sb.ToString(), TimeSpan.Zero, TimeSpan.FromMilliseconds(300), "en")).Snapshot
                        : presenter.UpdatePartial(new CaptionPartialUpdate(segmentId, sb.ToString(), EnglishWords[rng.Next(EnglishWords.Length)], "en")).Snapshot;

                    AssertModeSlotCounts(srcSnap);
                    if (hasDisplayedTranslation)
                    {
                        Assert.True(srcSnap.HasVisibleText, $"Trial {trial} step {step}: went blank after source update.");
                    }

                    if (sendLongFinal || rng.Next(0, 2) == 0)
                    {
                        segmentId++;
                    }
                }

                // Send 1..2 random (often out-of-order or stale) partial/final translations.
                int trCount = rng.Next(1, 3);
                for (int t = 0; t < trCount; t++)
                {
                    long maxKnown = Math.Max(1, segmentId);
                    long minPick = Math.Max(1, maxKnown - 3);
                    long targetSeg = rng.NextInt64(minPick, maxKnown + 1);
                    bool isFinal = rng.Next(0, 2) == 0;

                    int words = rng.Next(1, 5);
                    var tb = new StringBuilder();
                    for (int w = 0; w < words; w++)
                    {
                        string token = $"t{++wordSeq}";
                        AppendToken(tb, token, isCharLang: false);
                    }

                    string text = tb.ToString();
                    CaptionTranslationResult res = presenter.UpdateTranslation(
                        new CaptionTranslationUpdate(targetSeg, text, isFinal));

                    AssertModeSlotCounts(res.Snapshot);

                    // A stale partial/final for an already-final translation, a provisional one for an earlier segment, or
                    // a final for an earlier segment that already showed a translation must NEVER report Displayed. (A
                    // final for an earlier segment with no translation yet may fill its line before the newer one.)
                    if (finalizedTranslations.Contains(targetSeg) ||
                        (targetSeg < highestTranslatedSegId && (!isFinal || shownTranslations.Contains(targetSeg))))
                    {
                        Assert.NotEqual(CaptionTranslationDisposition.Displayed, res.Disposition);
                    }

                    if (res.Disposition == CaptionTranslationDisposition.Displayed)
                    {
                        shownTranslations.Add(targetSeg);
                        hasDisplayedTranslation = true;
                        highestTranslatedSegId = Math.Max(highestTranslatedSegId, targetSeg);
                        if (isFinal)
                        {
                            finalizedTranslations.Add(targetSeg);
                        }
                    }

                    if (hasDisplayedTranslation)
                    {
                        Assert.True(
                            res.Snapshot.HasVisibleText,
                            $"Trial {trial} step {step} (seed {seed}): Translation/Dual output went blank.");
                        Assert.True(
                            !res.Snapshot.TranslationLines[0].IsEmpty || !res.Snapshot.TranslationLines[1].IsEmpty,
                            $"Trial {trial} step {step} (seed {seed}): translation track went blank.");
                    }

                    AssertTranslationLineInvariants(
                        res.Snapshot.TranslationLines,
                        cellsPerLine,
                        trial,
                        step,
                        committedTranslationPrefixByLineId,
                        translationSlotByLineId,
                        translationLineIdByUniqueWord);
                }

                // Occasionally resize and assert translation track does not go blank or corrupt.
                if (rng.Next(0, 12) == 0 && hasDisplayedTranslation)
                {
                    cellsPerLine = rng.Next(6, 30);
                    CaptionPresentationSnapshot resized = presenter.SetCellsPerLine(cellsPerLine);
                    committedTranslationPrefixByLineId.Clear();
                    translationSlotByLineId.Clear();
                    translationLineIdByUniqueWord.Clear();
                    AssertModeSlotCounts(resized);
                    Assert.True(resized.HasVisibleText, $"Trial {trial} step {step}: blank after resize to {cellsPerLine}.");
                }
            }
        }
    }

    [Theory]
    [InlineData(41_001, false)]
    [InlineData(41_002, false)]
    [InlineData(41_003, true)]
    [InlineData(41_004, true)]
    public void Every_word_stays_visible_at_least_min_display_duration_across_widths_and_partial_modes(
        int seed,
        bool usePartials)
    {
        var rng = new Random(seed);
        TimeSpan minDisplay = TimeSpan.FromMilliseconds(1_200);

        for (int trial = 0; trial < 40; trial++)
        {
            int cellsPerLine = rng.Next(20, 43);
            var clock = new ManualTimeProvider();
            using var presenter = new CaptionPresenter(
                new CaptionPresenterOptions
                {
                    Mode = CaptionMode.Source,
                    CellsPerLine = cellsPerLine,
                    TargetLanguage = "vi",
                    MinDisplayDuration = minDisplay,
                },
                clock);

            DateTimeOffset lastTime = clock.GetUtcNow();
            var visibleNow = new HashSet<string>(StringComparer.Ordinal);
            var visibleDuration = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);

            void RecordSnapshot(CaptionPresentationSnapshot snap)
            {
                DateTimeOffset now = clock.GetUtcNow();
                TimeSpan elapsed = now - lastTime;
                if (elapsed > TimeSpan.Zero)
                {
                    foreach (string word in visibleNow)
                    {
                        visibleDuration[word] = visibleDuration.GetValueOrDefault(word) + elapsed;
                    }
                }

                visibleNow.Clear();
                foreach (CaptionLine line in snap.SourceLines)
                {
                    if (!line.IsEmpty)
                    {
                        foreach (string word in line.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        {
                            visibleNow.Add(word);
                        }
                    }
                }

                lastTime = now;
            }

            presenter.SnapshotChanged += (_, snap) => RecordSnapshot(snap);

            var expectedWords = new List<string>();
            int wordSeq = 0;
            int segments = rng.Next(8, 15);

            for (int seg = 1; seg <= segments; seg++)
            {
                int count = rng.Next(4, 13);
                string[] segWords = new string[count];
                for (int w = 0; w < count; w++)
                {
                    string word = $"w{++wordSeq:D3}{((w & 1) == 0 ? "a" : "bc")}";
                    segWords[w] = word;
                    expectedWords.Add(word);
                }

                if (usePartials)
                {
                    int committedCount = 0;
                    int partialStep = 0;
                    while (committedCount < count)
                    {
                        int add = rng.Next(1, 4);
                        committedCount = Math.Min(count, committedCount + add);
                        string committed = string.Join(' ', segWords, 0, committedCount);
                        string tail = committedCount < count && rng.Next(0, 2) == 0
                            ? (rng.Next(0, 2) == 0 ? segWords[committedCount] : $"tmp{seg}p{++partialStep}")
                            : string.Empty;

                        presenter.UpdatePartial(new CaptionPartialUpdate(seg, committed, tail, "en"));
                        clock.Advance(TimeSpan.FromMilliseconds(rng.Next(220, 480)));
                    }
                }

                string finalText = string.Join(' ', segWords);
                presenter.ApplyFinal(new CaptionFinalUpdate(seg, finalText, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));

                int charsPerSec = rng.Next(10, 16);
                int advanceMs = usePartials
                    ? rng.Next(350, 1_100)
                    : Math.Max(500, finalText.Length * 1_000 / charsPerSec);
                clock.Advance(TimeSpan.FromMilliseconds(advanceMs));
            }

            clock.Advance(TimeSpan.FromSeconds(25));
            RecordSnapshot(presenter.CurrentSnapshot);

            foreach (string word in expectedWords)
            {
                Assert.True(
                    visibleDuration.TryGetValue(word, out TimeSpan shown) && shown >= minDisplay,
                    $"Seed {seed} trial {trial} (width={cellsPerLine}, partials={usePartials}): word '{word}' visible for {shown.TotalMilliseconds:F0} ms (expected >= {minDisplay.TotalMilliseconds:F0} ms).");
            }
        }
    }

    private static void AssertTranslationLineInvariants(
        System.Collections.Immutable.ImmutableArray<CaptionLine> lines,
        int cellsPerLine,
        int trial,
        int step,
        Dictionary<long, string> committedPrefixByLineId,
        Dictionary<long, int> slotByLineId,
        Dictionary<string, long> lineIdByUniqueWord)
    {
        var seenWordsInSnapshot = new HashSet<string>(StringComparer.Ordinal);
        for (int slot = 0; slot < lines.Length; slot++)
        {
            CaptionLine line = lines[slot];
            Assert.Equal(0, line.CommittedSpan.Start);
            Assert.Equal(line.CommittedSpan.End, line.TailSpan.Start);
            Assert.Equal(line.Text.Length, line.TailSpan.End);

            if (line.IsEmpty)
            {
                continue;
            }

            Assert.True(
                line.CellWidth <= cellsPerLine,
                $"Trial {trial} step {step}: translation line '{line.Text}' width {line.CellWidth} exceeded {cellsPerLine}.");
            Assert.Equal(TextUnits.GetCellWidth(line.Text), line.CellWidth);

            // Unique tokens within the visible translation snapshot must never repeat/duplicate.
            foreach (string word in line.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                Assert.True(
                    seenWordsInSnapshot.Add(word),
                    $"Trial {trial} step {step}: duplicate translation token '{word}' in visible lines.");
            }

            if (slotByLineId.TryGetValue(line.LineId, out int previousSlot))
            {
                Assert.True(
                    slot <= previousSlot,
                    $"Trial {trial} step {step}: translation line {line.LineId} moved backward from slot {previousSlot} to slot {slot}.");
            }

            slotByLineId[line.LineId] = slot;

            string committedOnLine = line.CommittedText.ToString();
            if (committedOnLine.Length > 0)
            {
                if (committedPrefixByLineId.TryGetValue(line.LineId, out string? previousCommitted))
                {
                    Assert.True(
                        committedOnLine.StartsWith(previousCommitted, StringComparison.Ordinal),
                        $"Trial {trial} step {step}: translation committed text on line {line.LineId} disappeared/retracted from '{previousCommitted}' to '{committedOnLine}'.");
                }

                committedPrefixByLineId[line.LineId] = committedOnLine;

                foreach (string word in committedOnLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (lineIdByUniqueWord.TryGetValue(word, out long expectedLineId))
                    {
                        Assert.True(
                            expectedLineId == line.LineId,
                            $"Trial {trial} step {step}: committed translation token '{word}' moved from line {expectedLineId} to line {line.LineId}.");
                    }
                    else
                    {
                        lineIdByUniqueWord[word] = line.LineId;
                    }
                }
            }
        }
    }

    private static void AssertModeSlotCounts(CaptionPresentationSnapshot snap)
    {
        switch (snap.Mode)
        {
            case CaptionMode.Source:
                Assert.Equal(2, snap.SourceLines.Length);
                Assert.Empty(snap.TranslationLines);
                break;
            case CaptionMode.Translation:
                Assert.Empty(snap.SourceLines);
                Assert.Equal(2, snap.TranslationLines.Length);
                break;
            default:
                Assert.Equal(2, snap.SourceLines.Length);
                Assert.Equal(2, snap.TranslationLines.Length);
                break;
        }
    }

    private static void AssertSourceLineInvariants(
        System.Collections.Immutable.ImmutableArray<CaptionLine> lines,
        int cellsPerLine,
        int trial,
        int step,
        Dictionary<long, string> committedPrefixByLineId,
        Dictionary<long, int> slotByLineId,
        Dictionary<string, long> lineIdByUniqueWord,
        bool isCharLang)
    {
        for (int slot = 0; slot < lines.Length; slot++)
        {
            CaptionLine line = lines[slot];
            Assert.Equal(0, line.CommittedSpan.Start);
            Assert.Equal(line.CommittedSpan.End, line.TailSpan.Start);
            Assert.Equal(line.Text.Length, line.TailSpan.End);

            if (line.IsEmpty)
            {
                continue;
            }

            Assert.True(
                line.CellWidth <= cellsPerLine,
                $"Trial {trial} step {step}: line '{line.Text}' width {line.CellWidth} exceeded {cellsPerLine}.");
            Assert.Equal(TextUnits.GetCellWidth(line.Text), line.CellWidth);

            // Once a line has been in slot 0, it must never move back to slot 1.
            if (slotByLineId.TryGetValue(line.LineId, out int previousSlot))
            {
                Assert.True(
                    slot <= previousSlot,
                    $"Trial {trial} step {step}: line {line.LineId} moved backward from slot {previousSlot} to slot {slot}.");
            }

            slotByLineId[line.LineId] = slot;

            // Committed prefix on a line never retracts or reflows.
            string committedOnLine = line.CommittedText.ToString();
            if (committedOnLine.Length > 0)
            {
                if (committedPrefixByLineId.TryGetValue(line.LineId, out string? previousCommitted))
                {
                    Assert.True(
                        committedOnLine.StartsWith(previousCommitted, StringComparison.Ordinal),
                        $"Trial {trial} step {step}: line {line.LineId} committed retracted/reflowed from '{previousCommitted}' to '{committedOnLine}'.");
                }

                committedPrefixByLineId[line.LineId] = committedOnLine;

                // Each placed committed word must keep its exact LineId (no reflow across lines).
                if (!isCharLang)
                {
                    foreach (string word in committedOnLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!word.Contains('#'))
                        {
                            continue;
                        }

                        if (lineIdByUniqueWord.TryGetValue(word, out long expectedLineId))
                        {
                            Assert.True(
                                expectedLineId == line.LineId,
                                $"Trial {trial} step {step}: committed word '{word}' moved from line {expectedLineId} to line {line.LineId}.");
                        }
                        else
                        {
                            lineIdByUniqueWord[word] = line.LineId;
                        }
                    }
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
