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

                prevCommitted = result.Committed;
                prevUnitCount = result.CommittedUnits.Count;
            }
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
