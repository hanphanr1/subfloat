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
                IReadOnlyList<TextUnit> inputUnits = TextUnits.Tokenize(TextNormalizer.Normalize(hypothesis), language);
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
                AssertTailIsConsistentSuffix(inputUnits, result.TailUnits, result.Tail, language, $"Seq {sequence} step {step} ({language})");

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

            // Mutate an interior already-committed unit (leaving the boundary anchor intact) and keep extending.
            int mutatePos = rng.Next(0, committedAtRevision - 1);
            words[mutatePos] = vocab[(Array.IndexOf(vocab, words[mutatePos]) + 1) % vocab.Length];

            string prevCommitted = afterInitial.Committed;
            int prevUnitCount = afterInitial.CommittedUnits.Count;

            for (int len = 5; len <= words.Count; len++)
            {
                string hyp = string.Join(separator, words.Take(len));
                IReadOnlyList<TextUnit> inputUnits = TextUnits.Tokenize(TextNormalizer.Normalize(hyp), language);
                var result = stabilizer.Update(hyp);

                Assert.StartsWith(prevCommitted, result.Committed, StringComparison.Ordinal);
                Assert.True(result.CommittedUnits.Count >= prevUnitCount);
                AssertTailIsConsistentSuffix(inputUnits, result.TailUnits, result.Tail, language, $"Seq {sequence} len {len} ({language})");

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

    [Fact]
    public void Update_NumberFormattingCountChange_NeverCommitsWrongPrice()
    {
        var stabilizer = new HypothesisStabilizer("en");

        stabilizer.Update("it costs twenty");
        var r2 = stabilizer.Update("it costs twenty five");
        Assert.Equal("it costs twenty", r2.Committed);
        Assert.Equal("five", r2.Tail);

        var r3 = stabilizer.Update("it costs $25 dollars");
        Assert.Equal("it costs twenty", r3.Committed);
        Assert.DoesNotContain("twenty dollars", r3.Committed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("twenty dollars", $"{r3.Committed} {r3.Tail}", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$25", r3.Tail, StringComparison.Ordinal);
        Assert.Contains("dollars", r3.Tail, StringComparison.Ordinal);
        Assert.DoesNotContain("costs", r3.Tail, StringComparison.OrdinalIgnoreCase);

        var r4 = stabilizer.Update("it costs $25 dollars now");
        Assert.Equal("it costs twenty", r4.Committed);
        Assert.DoesNotContain("twenty dollars", r4.Committed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("twenty dollars", $"{r4.Committed} {r4.Tail}", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$25", r4.Tail, StringComparison.Ordinal);
        Assert.Contains("dollars", r4.Tail, StringComparison.Ordinal);
        Assert.Contains("now", r4.Tail, StringComparison.Ordinal);

        // If the anchor reappears in subsequent hypotheses, committing resumes cleanly on agreement.
        var r5 = stabilizer.Update("it costs twenty five dollars now");
        Assert.Equal("it costs twenty", r5.Committed);
        Assert.Equal("five dollars now", r5.Tail);

        var r6 = stabilizer.Update("it costs twenty five dollars now please");
        Assert.Equal("it costs twenty five dollars now", r6.Committed);
        Assert.Equal("please", r6.Tail);
    }

    [Fact]
    public void Update_ContractionGoingToGonna_NeverLosesGoOrCommitsGoingToThere()
    {
        // Variant A: contraction replaces the end of the committed prefix ("to").
        var stabilizerA = new HypothesisStabilizer("en");
        stabilizerA.Update("I'm going to");
        var a2 = stabilizerA.Update("I'm going to go");
        Assert.Equal("I'm going to", a2.Committed);
        Assert.Equal("go", a2.Tail);

        var a3 = stabilizerA.Update("I'm gonna go there now");
        string displayA3 = $"{a3.Committed} {a3.Tail}".Trim();
        Assert.Equal("I'm going to", a3.Committed);
        Assert.DoesNotContain("going to there", displayA3, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("go", a3.Tail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("I'm", a3.Tail, StringComparison.OrdinalIgnoreCase);

        var a4 = stabilizerA.Update("I'm gonna go there now please");
        string displayA4 = $"{a4.Committed} {a4.Tail}".Trim();
        Assert.Equal("I'm going to", a4.Committed);
        Assert.DoesNotContain("going to there", displayA4, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("go", a4.Tail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("please", a4.Tail, StringComparison.OrdinalIgnoreCase);

        // Variant B: "go" is already committed when "going to" contracts to "gonna".
        var stabilizerB = new HypothesisStabilizer("en");
        stabilizerB.Update("I'm going to go");
        var b2 = stabilizerB.Update("I'm going to go there");
        Assert.Equal("I'm going to go", b2.Committed);
        Assert.Equal("there", b2.Tail);

        var b3 = stabilizerB.Update("I'm gonna go there now");
        Assert.Equal("I'm going to go there", b3.Committed);
        Assert.Equal("now", b3.Tail);
        Assert.DoesNotContain("going to there", b3.Committed, StringComparison.OrdinalIgnoreCase);

        var b4 = stabilizerB.Update("I'm gonna go there now please");
        Assert.Equal("I'm going to go there now", b4.Committed);
        Assert.Equal("please", b4.Tail);
    }

    [Fact]
    public void Update_ContractionDoNotDont_NeverProducesDoNotOutThere()
    {
        // Variant A: "do not" committed before contraction to "don't".
        var stabilizerA = new HypothesisStabilizer("en");
        stabilizerA.Update("do not");
        var a2 = stabilizerA.Update("do not go");
        Assert.Equal("do not", a2.Committed);
        Assert.Equal("go", a2.Tail);

        var a3 = stabilizerA.Update("don't go out there");
        string displayA3 = $"{a3.Committed} {a3.Tail}".Trim();
        Assert.Equal("do not", a3.Committed);
        Assert.DoesNotContain("do not out there", displayA3, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("go", a3.Tail, StringComparison.OrdinalIgnoreCase);

        var a4 = stabilizerA.Update("don't go out there today");
        string displayA4 = $"{a4.Committed} {a4.Tail}".Trim();
        Assert.Equal("do not", a4.Committed);
        Assert.DoesNotContain("do not out there", displayA4, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("go", a4.Tail, StringComparison.OrdinalIgnoreCase);

        // Variant B: "do not go" committed before contraction to "don't".
        var stabilizerB = new HypothesisStabilizer("en");
        stabilizerB.Update("do not go");
        var b2 = stabilizerB.Update("do not go out");
        Assert.Equal("do not go", b2.Committed);
        Assert.Equal("out", b2.Tail);

        var b3 = stabilizerB.Update("don't go out there");
        Assert.Equal("do not go out", b3.Committed);
        Assert.Equal("there", b3.Tail);
        Assert.DoesNotContain("do not out there", $"{b3.Committed} {b3.Tail}", StringComparison.OrdinalIgnoreCase);

        var b4 = stabilizerB.Update("don't go out there today");
        Assert.Equal("do not go out there", b4.Committed);
        Assert.Equal("today", b4.Tail);
    }

    [Fact]
    public void Update_InsertedAdjectiveInCommittedPrefix_NeverDuplicatesSat()
    {
        var stabilizer = new HypothesisStabilizer("en");

        stabilizer.Update("the cat sat");
        var r2 = stabilizer.Update("the cat sat on");
        Assert.Equal("the cat sat", r2.Committed);
        Assert.Equal("on", r2.Tail);

        var r3 = stabilizer.Update("the black cat sat on the");
        Assert.Equal("the cat sat on", r3.Committed);
        Assert.Equal("the", r3.Tail);
        Assert.DoesNotContain("sat sat", $"{r3.Committed} {r3.Tail}", StringComparison.OrdinalIgnoreCase);

        var r4 = stabilizer.Update("the black cat sat on the mat");
        Assert.Equal("the cat sat on the", r4.Committed);
        Assert.Equal("mat", r4.Tail);
        Assert.DoesNotContain("sat sat", $"{r4.Committed} {r4.Tail}", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Update_VietnameseCountChangeAndToneMarkShift_AlignsByAnchorWithoutDuplication()
    {
        var anchored = new HypothesisStabilizer("vi");
        anchored.Update("Tôi đi học");
        var a2 = anchored.Update("Tôi đi học về");
        Assert.Equal("Tôi đi học", a2.Committed);
        Assert.Equal("về", a2.Tail);

        // Inserted word "mới" + dropped tone mark on anchor word "học" -> "hoc".
        var a3 = anchored.Update("Tôi mới đi hoc về nhà");
        Assert.Equal("Tôi đi học về", a3.Committed);
        Assert.Equal("nhà", a3.Tail);
        Assert.DoesNotContain("hoc", a3.Tail, StringComparison.OrdinalIgnoreCase);

        var a4 = anchored.Update("Tôi mới đi hoc về nhà rồi");
        Assert.Equal("Tôi đi học về nhà", a4.Committed);
        Assert.Equal("rồi", a4.Tail);

        // Number formatting revision at the committed boundary holds off committing.
        var unanchored = new HypothesisStabilizer("vi");
        unanchored.Update("giá hai mươi");
        var u2 = unanchored.Update("giá hai mươi lăm");
        Assert.Equal("giá hai mươi", u2.Committed);

        var u3 = unanchored.Update("giá 25 nghìn");
        Assert.Equal("giá hai mươi", u3.Committed);
        Assert.DoesNotContain("mươi nghìn", u3.Committed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("25", u3.Tail, StringComparison.Ordinal);

        var u4 = unanchored.Update("giá 25 nghìn đồng");
        Assert.Equal("giá hai mươi", u4.Committed);
        Assert.DoesNotContain("mươi nghìn", u4.Committed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Update_JapaneseAndChineseCountChangeRevisions_AlignByCharacterAnchor()
    {
        // Japanese contraction inside committed prefix with intact anchor "日".
        var jaAnchored = new HypothesisStabilizer("ja");
        jaAnchored.Update("今日は二十五日");
        var j2 = jaAnchored.Update("今日は二十五日で");
        Assert.Equal("今日は二十五日", j2.Committed);
        Assert.Equal("で", j2.Tail);

        var j3 = jaAnchored.Update("今日は25日です");
        Assert.Equal("今日は二十五日で", j3.Committed);
        Assert.Equal("す", j3.Tail);

        var j4 = jaAnchored.Update("今日は25日ですね");
        Assert.Equal("今日は二十五日です", j4.Committed);
        Assert.Equal("ね", j4.Tail);

        // Japanese boundary rewrite holds off committing instead of falling back to index k.
        var jaUnanchored = new HypothesisStabilizer("ja");
        jaUnanchored.Update("今日は二十五");
        jaUnanchored.Update("今日は二十五日");
        var ju3 = jaUnanchored.Update("今日は25日です");
        Assert.Equal("今日は二十五", ju3.Committed);
        Assert.DoesNotContain("五です", ju3.Committed, StringComparison.Ordinal);
        Assert.Contains("25", ju3.Tail, StringComparison.Ordinal);

        var ju4 = jaUnanchored.Update("今日は25日ですね");
        Assert.Equal("今日は二十五", ju4.Committed);
        Assert.DoesNotContain("五です", ju4.Committed, StringComparison.Ordinal);

        // Chinese insertion inside committed prefix keeps anchor "去公园".
        var zh = new HypothesisStabilizer("zh");
        zh.Update("我们去公园");
        var z2 = zh.Update("我们去公园玩");
        Assert.Equal("我们去公园", z2.Committed);
        Assert.Equal("玩", z2.Tail);

        var z3 = zh.Update("我们一起去公园玩吧");
        Assert.Equal("我们去公园玩", z3.Committed);
        Assert.Equal("吧", z3.Tail);

        var z4 = zh.Update("我们一起去公园玩吧明天");
        Assert.Equal("我们去公园玩吧", z4.Committed);
        Assert.Equal("明天", z4.Tail);
    }

    [Fact]
    public void Update_Seeded1000SequencesWithPrefixInsertDeleteReplace_PreservesAllInvariants()
    {
        var rng = new Random(20261207);
        string[] languages = { "en", "vi", "ja", "zh" };
        // Distinct tokens per sequence prevent ambiguous natural duplicates so we can verify zero duplication.
        string[][] vocabularies =
        {
            new[] { "alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel", "india", "juliet", "kilo", "lima", "mike", "november", "oscar", "papa" },
            new[] { "một", "hai", "ba", "bốn", "năm", "sáu", "bảy", "tám", "chín", "mười", "sáng", "trưa", "chiều", "tối", "đêm", "mai" },
            new[] { "あ", "い", "う", "え", "お", "か", "き", "く", "け", "こ", "さ", "し", "す", "せ", "そ", "た" },
            new[] { "一", "二", "三", "四", "五", "六", "七", "八", "九", "十", "东", "南", "西", "北", "中", "大" },
        };
        string[][] replacements =
        {
            new[] { "extra1", "extra2", "extra3", "extra4" },
            new[] { "thêm", "mới", "rất", "quá" },
            new[] { "な", "に", "ぬ", "ね" },
            new[] { "新", "旧", "好", "多" },
        };

        for (int sequence = 0; sequence < 1000; sequence++)
        {
            int langIndex = sequence % languages.Length;
            string language = languages[langIndex];
            string[] vocab = vocabularies[langIndex];
            string[] extraPool = replacements[langIndex];
            string separator = TextUnits.IsCharacterLanguage(language) ? string.Empty : " ";

            var stabilizer = new HypothesisStabilizer(language);
            var stream = vocab.OrderBy(_ => rng.Next()).Take(12).ToList();

            // Commit the first 4 unique units.
            var r1 = stabilizer.Update(string.Join(separator, stream.Take(4)));
            var r2 = stabilizer.Update(string.Join(separator, stream.Take(5)));
            Assert.Equal(4, r2.CommittedUnits.Count);

            string prevCommitted = r2.Committed;
            int prevCommittedCount = r2.CommittedUnits.Count;
            IReadOnlyList<TextUnit> prevInputUnits = TextUnits.Tokenize(
                TextNormalizer.Normalize(string.Join(separator, stream.Take(5))),
                language);
            var working = new List<string>(stream.Take(5));
            int nextStreamIndex = 5;

            int mutationSteps = rng.Next(4, 8);
            for (int step = 0; step < mutationSteps; step++)
            {
                // Apply insert, delete, or replace inside the committed region on early steps.
                if (step < 3 && working.Count >= 2)
                {
                    int op = rng.Next(4);
                    int regionLimit = Math.Min(working.Count, Math.Max(1, prevCommittedCount));
                    if (op == 0)
                    {
                        // Insert inside committed prefix.
                        int pos = rng.Next(0, regionLimit);
                        working.Insert(pos, extraPool[rng.Next(extraPool.Length)]);
                    }
                    else if (op == 1 && working.Count > 2)
                    {
                        // Delete inside committed prefix.
                        int pos = rng.Next(0, regionLimit);
                        working.RemoveAt(pos);
                    }
                    else if (op == 2)
                    {
                        // Replace inside committed prefix (including possibly the boundary unit).
                        int pos = rng.Next(0, regionLimit);
                        working[pos] = extraPool[rng.Next(extraPool.Length)];
                    }
                    else if (language == "vi")
                    {
                        // Tone-mark / NFD change on a unit inside the committed prefix.
                        int pos = rng.Next(0, regionLimit);
                        working[pos] = rng.Next(2) == 0
                            ? TextUnits.FoldDiacritics(working[pos])
                            : working[pos].Normalize(NormalizationForm.FormD);
                    }
                }

                // Append next unique unit from stream to simulate growing ASR output.
                if (nextStreamIndex < stream.Count)
                {
                    working.Add(stream[nextStreamIndex++]);
                }

                string hyp = string.Join(separator, working);
                IReadOnlyList<TextUnit> inputUnits = TextUnits.Tokenize(TextNormalizer.Normalize(hyp), language);
                StabilizationResult result = stabilizer.Update(hyp);

                // Invariant 1: committed prefix never shrinks.
                Assert.True(
                    result.Committed.StartsWith(prevCommitted, StringComparison.Ordinal),
                    $"Seq {sequence} step {step} ({language}): committed '{result.Committed}' shrank from '{prevCommitted}'.");
                Assert.True(
                    result.CommittedUnits.Count >= prevCommittedCount,
                    $"Seq {sequence} step {step} ({language}): committed count shrank.");

                // Invariant 2: tail is an exact, consistent suffix of the latest hypothesis.
                AssertTailIsConsistentSuffix(inputUnits, result.TailUnits, result.Tail, language, $"Seq {sequence} step {step} ({language})");

                // Invariant 3: any newly committed units must have been in consecutive agreement
                // between the previous and current hypotheses.
                if (result.CommittedUnits.Count > prevCommittedCount)
                {
                    int addedCount = result.CommittedUnits.Count - prevCommittedCount;
                    AssertContainsEquivalentSubsequence(
                        prevInputUnits,
                        result.CommittedUnits,
                        prevCommittedCount,
                        addedCount,
                        $"Seq {sequence} step {step} ({language}) prev");
                    AssertContainsEquivalentSubsequence(
                        inputUnits,
                        result.CommittedUnits,
                        prevCommittedCount,
                        addedCount,
                        $"Seq {sequence} step {step} ({language}) cur");
                }

                // Invariant 4: no unit in committed is duplicated in tail (all base stream units are unique).
                var committedKeys = new HashSet<string>(
                    result.CommittedUnits.Select(u => u.DiacriticFoldedKey),
                    StringComparer.Ordinal);
                foreach (TextUnit tailUnit in result.TailUnits)
                {
                    Assert.False(
                        committedKeys.Contains(tailUnit.DiacriticFoldedKey),
                        $"Seq {sequence} step {step} ({language}): tail unit '{tailUnit.Text}' duplicates committed '{result.Committed}' (hyp='{hyp}', tail='{result.Tail}').");
                }

                prevCommitted = result.Committed;
                prevCommittedCount = result.CommittedUnits.Count;
                prevInputUnits = inputUnits;
            }
        }
    }

    private static void AssertContainsEquivalentSubsequence(
        IReadOnlyList<TextUnit> haystack,
        IReadOnlyList<TextUnit> committedUnits,
        int start,
        int length,
        string context)
    {
        bool found = false;
        for (int i = 0; i <= haystack.Count - length; i++)
        {
            bool match = true;
            for (int j = 0; j < length; j++)
            {
                if (!TextUnits.AreEquivalent(haystack[i + j], committedUnits[start + j], ignoreDiacritics: false))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                found = true;
                break;
            }
        }

        Assert.True(found, $"{context}: newly committed units were not in agreement.");
    }

    private static void AssertTailIsConsistentSuffix(
        IReadOnlyList<TextUnit> inputUnits,
        IReadOnlyList<TextUnit> tailUnits,
        string tailText,
        string language,
        string context)
    {
        Assert.True(
            tailUnits.Count <= inputUnits.Count,
            $"{context}: tail unit count {tailUnits.Count} exceeded input unit count {inputUnits.Count}.");

        int offset = inputUnits.Count - tailUnits.Count;
        for (int i = 0; i < tailUnits.Count; i++)
        {
            Assert.Equal(inputUnits[offset + i].Text, tailUnits[i].Text);
        }

        Assert.Equal(TextUnits.JoinUnits(tailUnits, language), tailText);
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
