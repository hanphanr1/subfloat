using System.Text;
using SubFloat.Core.Text;
using Xunit;

namespace SubFloat.Core.Tests.Text;

public sealed class HypothesisStabilizerTests
{
    [Fact]
    public void Update_CommittedPrefixNeverShrinksAcross1000RandomSequences()
    {
        var rng = new Random(20261205);
        string[] languages = { "en", "vi", "ja", "zh" };
        string[][] vocabularies =
        {
            new[] { "the", "quick", "brown", "fox", "jumps", "over", "lazy", "dog", "hello", "world", "caption", "stream" },
            new[] { "xin", "chào", "các", "bạn", "hôm", "nay", "trời", "đẹp", "quá", "tiếng", "Việt", "cảm", "ơn" },
            new[] { "今", "日", "は", "い", "い", "天", "気", "で", "す", "ね", "あ", "り", "が", "と", "う" },
            new[] { "今", "天", "天", "气", "很", "好", "谢", "谢", "大", "家", "欢", "迎", "收", "看" },
        };

        for (int sequence = 0; sequence < 1000; sequence++)
        {
            int langIndex = sequence % languages.Length;
            string language = languages[langIndex];
            string[] vocab = vocabularies[langIndex];
            bool isCharLang = TextUnits.IsCharacterLanguage(language);

            var stabilizer = new HypothesisStabilizer(language, ignoreDiacritics: rng.Next(2) == 0);
            string prevCommitted = string.Empty;
            int prevUnitCount = 0;
            var baseSequence = Enumerable.Range(0, rng.Next(4, 10))
                .Select(_ => vocab[rng.Next(vocab.Length)])
                .ToList();

            int steps = rng.Next(5, 16);
            for (int step = 0; step < steps; step++)
            {
                string hypothesis = BuildRandomHypothesis(rng, baseSequence, vocab, isCharLang, step);
                int inputUnitCount = TextUnits.Tokenize(TextNormalizer.Normalize(hypothesis), language).Count;
                StabilizationResult result = stabilizer.Update(hypothesis);

                Assert.True(
                    result.Committed.StartsWith(prevCommitted, StringComparison.Ordinal),
                    $"Seq {sequence} step {step} ({language}): committed '{result.Committed}' did not preserve prefix '{prevCommitted}'.");
                Assert.True(
                    result.Committed.Length >= prevCommitted.Length,
                    $"Seq {sequence} step {step} ({language}): committed length shrank from {prevCommitted.Length} to {result.Committed.Length}.");
                Assert.True(
                    result.CommittedUnits.Count >= prevUnitCount,
                    $"Seq {sequence} step {step} ({language}): committed unit count shrank from {prevUnitCount} to {result.CommittedUnits.Count}.");
                Assert.Equal(
                    Math.Max(0, inputUnitCount - result.CommittedUnits.Count),
                    result.TailUnits.Count);

                prevCommitted = result.Committed;
                prevUnitCount = result.CommittedUnits.Count;
            }
        }
    }

    [Fact]
    public void Update_RevisedCommittedWordThatPersists_StillCommitsLaterWordsAndNeverDuplicates()
    {
        var stabilizer = new HypothesisStabilizer("en");

        var r1 = stabilizer.Update("the cat sat");
        Assert.Equal(string.Empty, r1.Committed);
        Assert.Equal("the cat sat", r1.Tail);

        var r2 = stabilizer.Update("the cat sat on");
        Assert.Equal("the cat sat", r2.Committed);
        Assert.Equal("on", r2.Tail);

        // Word 1 ("cat") is revised to "cap" and persists; "on" still agrees after committed prefix.
        var r3 = stabilizer.Update("the cap sat on the");
        Assert.Equal("the cat sat on", r3.Committed);
        Assert.Equal("the", r3.Tail);
        Assert.Equal("the cat sat on the", $"{r3.Committed} {r3.Tail}");

        // Later words continue committing while the revision persists.
        var r4 = stabilizer.Update("the cap sat on the mat today");
        Assert.Equal("the cat sat on the", r4.Committed);
        Assert.Equal("mat today", r4.Tail);
        Assert.Equal("the cat sat on the mat today", $"{r4.Committed} {r4.Tail}");
    }

    [Fact]
    public void Update_RevisedCommittedWordWithUnstableTailChange_StillAdvancesOnNextAgreement()
    {
        var stabilizer = new HypothesisStabilizer("en");

        stabilizer.Update("the cat sat");
        var r2 = stabilizer.Update("the cat sat on");
        Assert.Equal("the cat sat", r2.Committed);
        Assert.Equal("on", r2.Tail);

        // Revision inside committed prefix AND tail word changes ("on" -> "in").
        var r3 = stabilizer.Update("the cap sat in the");
        Assert.Equal("the cat sat", r3.Committed);
        Assert.Equal("in the", r3.Tail);

        // Tail stabilizes while the earlier revision persists.
        var r4 = stabilizer.Update("the cap sat in the box");
        Assert.Equal("the cat sat in the", r4.Committed);
        Assert.Equal("box", r4.Tail);
    }

    [Fact]
    public void Update_VietnameseRevisedCommittedWord_NeverDuplicatesAndContinuesCommitting()
    {
        var stabilizer = new HypothesisStabilizer("vi");

        stabilizer.Update("Tôi đã đi");
        var r2 = stabilizer.Update("Tôi đã đi học");
        Assert.Equal("Tôi đã đi", r2.Committed);
        Assert.Equal("học", r2.Tail);

        // First committed word "Tôi" is revised to "Tối" in the partial hypothesis.
        var r3 = stabilizer.Update("Tối đã đi học về");
        Assert.Equal("Tôi đã đi học", r3.Committed);
        Assert.Equal("về", r3.Tail);
        Assert.Equal("Tôi đã đi học về", $"{r3.Committed} {r3.Tail}");

        var r4 = stabilizer.Update("Tối đã đi học về nhà");
        Assert.Equal("Tôi đã đi học về", r4.Committed);
        Assert.Equal("nhà", r4.Tail);
    }

    [Fact]
    public void Update_SeededSequencesWithMidPrefixRevisions_NeverShrinkDuplicateOrStall()
    {
        var rng = new Random(20261206);
        string[] languages = { "en", "vi", "ja", "zh" };
        string[][] vocabularies =
        {
            new[] { "the", "cat", "cap", "sat", "on", "mat", "under", "warm", "sun", "today", "now", "here" },
            new[] { "Tôi", "Tối", "đã", "đi", "học", "về", "nhà", "rồi", "hôm", "nay", "sớm", "quá" },
            new[] { "今", "日", "は", "い", "い", "天", "気", "で", "す", "ね", "本", "当" },
            new[] { "今", "天", "天", "气", "真", "好", "我", "们", "去", "公", "园", "吧" },
        };

        for (int sequence = 0; sequence < 200; sequence++)
        {
            int langIndex = sequence % languages.Length;
            string language = languages[langIndex];
            string[] vocab = vocabularies[langIndex];
            string separator = TextUnits.IsCharacterLanguage(language) ? string.Empty : " ";

            var stabilizer = new HypothesisStabilizer(language);
            var words = Enumerable.Range(0, 8)
                .Select(i => vocab[(sequence + i) % vocab.Length])
                .ToList();

            // Commit the first 3 units cleanly.
            stabilizer.Update(string.Join(separator, words.Take(3)));
            var afterInitial = stabilizer.Update(string.Join(separator, words.Take(4)));
            int committedAtRevision = afterInitial.CommittedUnits.Count;
            Assert.True(committedAtRevision >= 3);

            // Mutate an already-committed unit and keep extending the hypothesis.
            int mutatePos = rng.Next(0, committedAtRevision);
            words[mutatePos] = vocab[(Array.IndexOf(vocab, words[mutatePos]) + 1) % vocab.Length];

            string prevCommitted = afterInitial.Committed;
            int prevUnitCount = afterInitial.CommittedUnits.Count;

            for (int len = 5; len <= words.Count; len++)
            {
                string hyp = string.Join(separator, words.Take(len));
                int inputUnits = TextUnits.Tokenize(TextNormalizer.Normalize(hyp), language).Count;
                var result = stabilizer.Update(hyp);

                Assert.StartsWith(prevCommitted, result.Committed, StringComparison.Ordinal);
                Assert.True(result.CommittedUnits.Count >= prevUnitCount);
                Assert.Equal(Math.Max(0, inputUnits - result.CommittedUnits.Count), result.TailUnits.Count);

                prevCommitted = result.Committed;
                prevUnitCount = result.CommittedUnits.Count;
            }

            // Despite the persisted earlier revision, later agreed units must have committed.
            Assert.True(
                prevUnitCount > committedAtRevision,
                $"Seq {sequence} ({language}): committed stalled at {prevUnitCount} after mid-prefix revision.");
        }
    }

    [Fact]
    public void Update_VietnameseWithToneMarks_CommitsLongestCommonWordPrefixAndKeepsToneMarks()
    {
        var stabilizer = new HypothesisStabilizer("vi");

        var r1 = stabilizer.Update("Xin chào các");
        Assert.Equal(string.Empty, r1.Committed);
        Assert.Equal("Xin chào các", r1.Tail);

        var r2 = stabilizer.Update("Xin chào các bạn hôm");
        Assert.Equal("Xin chào các", r2.Committed);
        Assert.Equal("bạn hôm", r2.Tail);

        // Adversarial retraction: model suddenly outputs fewer or different leading words.
        var r3 = stabilizer.Update("Xin chao mọi người");
        Assert.Equal("Xin chào các", r3.Committed);

        // Next matching extension continues monotonically without losing committed words.
        var r4 = stabilizer.Update("Xin chào các bạn hôm nay trời rất đẹp");
        Assert.Equal("Xin chào các", r4.Committed);

        var r5 = stabilizer.Update("Xin chào các bạn hôm nay trời rất mát");
        Assert.Equal("Xin chào các bạn hôm nay trời rất", r5.Committed);
        Assert.Equal("mát", r5.Tail);
    }

    [Fact]
    public void Update_VietnameseToneMarks_NfdAndNfcAgreeWhenNormalized()
    {
        var stabilizer = new HypothesisStabilizer("vi");

        var r1 = stabilizer.Update("Tie\u0302\u0301ng Vie\u0323\u0302t ra\u0302\u0301t hay");
        Assert.Equal(string.Empty, r1.Committed);

        var r2 = stabilizer.Update("Tiếng Việt rất đẹp");
        Assert.Equal("Tiếng Việt rất", r2.Committed);
        Assert.Equal("đẹp", r2.Tail);
    }

    [Fact]
    public void Update_English_CommitsAgreedPrefixWords()
    {
        var stabilizer = new HypothesisStabilizer("en");

        var r1 = stabilizer.Update("The quick brown");
        Assert.Equal(string.Empty, r1.Committed);
        Assert.Equal("The quick brown", r1.Tail);

        var r2 = stabilizer.Update("The quick brown fox jumps");
        Assert.Equal("The quick brown", r2.Committed);
        Assert.Equal("fox jumps", r2.Tail);

        var r3 = stabilizer.Update("The quick brown fox jumps over the lazy dog");
        Assert.Equal("The quick brown fox jumps", r3.Committed);
        Assert.Equal("over the lazy dog", r3.Tail);
    }

    [Theory]
    [InlineData("ja", "今日は", "今日はいい天気", "今日は", "いい天気")]
    [InlineData("zh", "今天天", "今天天气很好", "今天天", "气很好")]
    public void Update_JapaneseAndChinese_CommitsPerCharacterPrefix(
        string language,
        string firstHypothesis,
        string secondHypothesis,
        string expectedCommitted,
        string expectedTail)
    {
        var stabilizer = new HypothesisStabilizer(language);

        var first = stabilizer.Update(firstHypothesis);
        Assert.Equal(string.Empty, first.Committed);

        var second = stabilizer.Update(secondHypothesis);
        Assert.Equal(expectedCommitted, second.Committed);
        Assert.Equal(expectedTail, second.Tail);
    }

    [Fact]
    public void Finalize_AllowsWholeSegmentRevisionAndResetsState()
    {
        var stabilizer = new HypothesisStabilizer("en");
        stabilizer.Update("Testing one");
        stabilizer.Update("Testing one two");

        var finalResult = stabilizer.Finalize("Testing one two three!");
        Assert.True(finalResult.IsFinal);
        Assert.Equal("Testing one two three!", finalResult.Committed);
        Assert.Equal(string.Empty, finalResult.Tail);

        // After Finalize, stabilizer is ready for a new segment.
        Assert.Equal(string.Empty, stabilizer.CommittedText);
        Assert.Empty(stabilizer.CommittedUnits);
    }

    private static string BuildRandomHypothesis(
        Random rng,
        List<string> baseSequence,
        string[] vocab,
        bool isCharLang,
        int step)
    {
        int mode = rng.Next(5);
        string separator = isCharLang ? string.Empty : " ";

        if (mode == 0)
        {
            return string.Empty;
        }

        if (mode == 1)
        {
            // Completely unrelated short sequence to stress-test retraction protection.
            int len = rng.Next(1, 5);
            return string.Join(separator, Enumerable.Range(0, len).Select(_ => vocab[rng.Next(vocab.Length)]));
        }

        // Prefix of growing base sequence + optional random tail + occasional NFD or punctuation.
        int prefixLen = Math.Min(baseSequence.Count, Math.Max(1, (step / 2) + rng.Next(0, 4)));
        var tokens = new List<string>(baseSequence.Take(prefixLen));
        int extra = rng.Next(0, 4);
        for (int i = 0; i < extra; i++)
        {
            tokens.Add(vocab[rng.Next(vocab.Length)]);
        }

        string raw = string.Join(separator, tokens);
        if (rng.Next(4) == 0)
        {
            raw = raw.Normalize(NormalizationForm.FormD);
        }

        if (rng.Next(3) == 0 && raw.Length > 0)
        {
            raw += isCharLang ? "。" : ".";
        }

        return raw;
    }
}
