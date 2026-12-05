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

    [Theory]
    [InlineData("en", false, "the cat sat", "the cat sat on", "the cap sat on the", "the cap sat on the mat today", "")]
    [InlineData("en", false, "the cat sat", "the cat sat on", "the cap sat in the", "the cap sat in the box", "")]
    [InlineData("vi", false, "Tôi đã đi", "Tôi đã đi học", "Tối đã đi học về", "Tối đã đi học về nhà", "học về nhà")]
    public void Update_PersistentRevisionsDoNotAgreeBeyondTheOriginalPrefix(
        string language,
        bool ignoreDiacritics,
        string first,
        string second,
        string revision,
        string extension,
        string tail)
    {
        var stabilizer = new HypothesisStabilizer(language, ignoreDiacritics);

        Assert.Equal(string.Empty, stabilizer.Update(first).Committed);
        Assert.Equal(first, stabilizer.Update(second).Committed);
        Assert.Equal(first, stabilizer.Update(revision).Committed);

        var result = stabilizer.Update(extension);
        Assert.Equal(first, result.Committed);
        Assert.Equal(tail, result.Tail);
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
    public void Finalize_ExtendsTheCommittedPrefixAndResetsState()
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

    [Theory]
    [InlineData("en", false, "it costs twenty", "it costs twenty five", "it costs $25 dollars", "it costs $25 dollars now", "")]
    [InlineData("en", false, "I'm going to", "I'm going to go", "I'm gonna go there now", "I'm gonna go there now please", "")]
    [InlineData("en", false, "I'm going to go", "I'm going to go there", "I'm gonna go there now", "I'm gonna go there now please", "")]
    [InlineData("en", false, "do not", "do not go", "don't go out there", "don't go out there today", "")]
    [InlineData("en", false, "do not go", "do not go out", "don't go out there", "don't go out there today", "")]
    [InlineData("en", false, "the cat sat", "the cat sat on", "the black cat sat on the", "the black cat sat on the mat", "")]
    [InlineData("vi", true, "Tôi đi học", "Tôi đi học về", "Tôi mới đi hoc về nhà", "Tôi mới đi hoc về nhà rồi", "về nhà rồi")]
    [InlineData("vi", false, "Tôi đi học", "Tôi đi học về", "Tôi mới đi hoc về nhà", "Tôi mới đi hoc về nhà rồi", "")]
    [InlineData("vi", false, "giá hai mươi", "giá hai mươi lăm", "giá 25 nghìn", "giá 25 nghìn đồng", "")]
    [InlineData("ja", false, "今日は二十五日", "今日は二十五日で", "今日は25日です", "今日は25日ですね", "")]
    [InlineData("ja", false, "今日は二十五", "今日は二十五日", "今日は25日です", "今日は25日ですね", "")]
    [InlineData("zh", false, "我们去公园", "我们去公园玩", "我们一起去公园玩吧", "我们一起去公园玩吧明天", "玩吧明天")]
    public void Update_CountChangingRevisionsNeverCommitAcrossTheDisagreement(
        string language,
        bool ignoreDiacritics,
        string first,
        string second,
        string revision,
        string extension,
        string tail)
    {
        var stabilizer = new HypothesisStabilizer(language, ignoreDiacritics);

        stabilizer.Update(first);
        Assert.Equal(first, stabilizer.Update(second).Committed);
        Assert.Equal(first, stabilizer.Update(revision).Committed);

        var result = stabilizer.Update(extension);
        Assert.Equal(first, result.Committed);
        Assert.Equal(tail, result.Tail);
    }

    [Theory]
    [InlineData("it gets more and more", "it gets more and", "")]
    [InlineData("I'm going to", "I'm gonna go to the shop", "")]
    [InlineData("meeting on 5 December", "meeting on December 5 at noon", "at noon")]
    [InlineData("see you at half past five", "see you at five thirty tomorrow", "")]
    [InlineData("thank you thank you", "thank you thank", "")]
    [InlineData("and then we will", "and then we'll go home", "")]
    [InlineData("OK", "okay", "")]
    [InlineData("open the data base", "open the database now", "")]
    [InlineData("open the database", "open the data base now", "")]
    [InlineData("it is fifty per cent", "it is 50 percent today", "")]
    public void Update_RepeatedShrinkReorderingOrAlternateFormCannotGrowCommittedPrefix(
        string original,
        string revision,
        string tail)
    {
        var stabilizer = new HypothesisStabilizer("en");
        stabilizer.Update(original);
        Assert.Equal(original, stabilizer.Update(original).Committed);

        for (int i = 0; i < 2; i++)
        {
            var result = stabilizer.Update(revision);
            Assert.Equal(original, result.Committed);
            Assert.Equal(tail, result.Tail);
        }
    }

    [Fact]
    public void Update_ResumesOnlyAfterTwoHypothesesAgainStartWithCommittedPrefix()
    {
        var stabilizer = new HypothesisStabilizer("en");
        stabilizer.Update("it costs twenty");
        stabilizer.Update("it costs twenty five");
        stabilizer.Update("it costs $25 dollars now");

        var restored = stabilizer.Update("it costs twenty five dollars now");
        Assert.Equal("it costs twenty", restored.Committed);
        Assert.Equal("five dollars now", restored.Tail);

        var confirmed = stabilizer.Update("it costs twenty five dollars now please");
        Assert.Equal("it costs twenty five dollars now", confirmed.Committed);
        Assert.Equal("please", confirmed.Tail);
    }

    [Fact]
    public void Update_CompatibleHypothesisKeepsGenuineRepeatedWordsInTheTail()
    {
        var stabilizer = new HypothesisStabilizer("en");
        stabilizer.Update("thank you");
        var repeated = stabilizer.Update("thank you thank you");

        Assert.Equal("thank you", repeated.Committed);
        Assert.Equal("thank you", repeated.Tail);
        Assert.Equal("thank you thank you", stabilizer.Update("thank you thank you").Committed);
    }

    [Theory]
    [InlineData("en", "the cat sat", "the very quiet black spotted house cat sat today")]
    [InlineData("en", "I'm going to", "I'm gonna go to the shop")]
    [InlineData("en", "it costs twenty", "it costs $25 dollars now")]
    [InlineData("en", "thank you thank you", "thank you thank")]
    [InlineData("en", "hello", "unrelated sentence")]
    [InlineData("ja", "今日は Windows", "今日の今日は Windows を使う")]
    [InlineData("en", "the cat sat", "the black cat sat on the mat")]
    [InlineData("en", "So we went to the", "We went to the shop so we bought bread")]
    [InlineData("en", "I have two", "I have 2 dogs and a cat")]
    [InlineData("ja", "今日は Windows", "明日は Windows を使う！")]
    public void Finalize_ContradictingHypothesisReturnsTheWholeFinal(string language, string original, string revision)
    {
        var stabilizer = new HypothesisStabilizer(language);
        stabilizer.Update(original);
        Assert.Equal(original, stabilizer.Update(original).Committed);

        var result = stabilizer.Finalize(revision);

        Assert.True(result.IsFinal);
        Assert.Equal(revision, result.Committed);
        Assert.Empty(result.Tail);
        Assert.Empty(result.TailUnits);
        Assert.Equal(revision, TextUnits.JoinUnits(result.CommittedUnits, language));
        Assert.Empty(stabilizer.CommittedUnits);
        Assert.Empty(stabilizer.Update(original).Committed);
    }

    [Fact]
    public void Finalize_NullReturnsTheWholeContradictingLatestHypothesis()
    {
        const string original = "So we went to the";
        const string revision = "We went to the shop, so we bought bread.";
        var stabilizer = new HypothesisStabilizer("en");
        stabilizer.Update(original);
        Assert.Equal(original, stabilizer.Update(original).Committed);
        Assert.Equal(original, stabilizer.Update(revision).Committed);

        var result = stabilizer.Finalize(null);

        Assert.True(result.IsFinal);
        Assert.Equal(revision, result.Committed);
        Assert.Empty(result.Tail);
        Assert.Empty(result.TailUnits);
        Assert.Equal(revision, TextUnits.JoinUnits(result.CommittedUnits, "en"));
    }

    [Fact]
    public void Finalize_WithoutArgumentUsesLatestNormalizedExtension()
    {
        var stabilizer = new HypothesisStabilizer("vi", ignoreDiacritics: true);
        stabilizer.Update("Tôi đã");
        stabilizer.Update("TÔI ĐÃ");
        stabilizer.Update("Toi da đi học".Normalize(NormalizationForm.FormD));

        Assert.Equal("Toi da đi học", stabilizer.Finalize().Committed);
    }

    [Fact]
    public void Update_MixedScriptKeepsTheSpacingOfEachAppendedSpan()
    {
        var stabilizer = new HypothesisStabilizer("ja");
        stabilizer.Update("今日は");
        Assert.Equal("今日は", stabilizer.Update("今日は Windows").Committed);
        Assert.Equal("今日は Windows", stabilizer.Update("今日は Windows を使う").Committed);
        Assert.Equal("今日は Windows を使う", stabilizer.Update("今日は Windows を使う").Committed);
    }

    [Fact]
    public void Update_CharacterSpacingUsesTheNewSpanEvenWhenEarlierOffsetsShift()
    {
        var stabilizer = new HypothesisStabilizer("ja");
        stabilizer.Update("あ い う");
        Assert.Equal("あ い う", stabilizer.Update("あ い う え").Committed);
        Assert.Equal("あ い うえ", stabilizer.Update("あ い うえ お").Committed);
        Assert.Equal("あ い うえ お", stabilizer.Update("あいうえ お か").Committed);
    }

    [Fact]
    public void Update_ResetClearsPreviousAgreement()
    {
        var stabilizer = new HypothesisStabilizer("en");
        stabilizer.Update("we will");
        stabilizer.Update("we will");
        stabilizer.Reset();

        Assert.Empty(stabilizer.CommittedUnits);
        Assert.Empty(stabilizer.CommittedText);
        Assert.Empty(stabilizer.Update("we will").Committed);
    }

    [Fact]
    public void Update_TenThousandWordHypothesesWithSmallAndLargeRevisionsStayUnderOneSecond()
    {
        string original = string.Join(" ", Enumerable.Range(0, 10_000).Select(i => $"word{i}"));
        string earlyInsertion = original.Insert(original.IndexOf("word20", StringComparison.Ordinal), "new ") + " ending";
        string largeRevision = string.Join(" ", Enumerable.Repeat("different", 10_000));
        var stabilizer = new HypothesisStabilizer("en");

        // Warm up the normalisation and alignment paths before measuring.
        stabilizer.Update("before after");
        stabilizer.Update("before after");
        stabilizer.Update("before some after ending");
        stabilizer.Reset();

        var timer = System.Diagnostics.Stopwatch.StartNew();
        stabilizer.Update(original);
        Assert.Equal(10_000, stabilizer.Update(original).CommittedUnits.Count);
        var early = stabilizer.Update(earlyInsertion);
        var large = stabilizer.Update(largeRevision);
        timer.Stop();

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1), $"10k-word alignment took {timer.Elapsed}.");
        Assert.Equal(original, early.Committed);
        Assert.Equal("ending", early.Tail);
        Assert.Equal(original, large.Committed);
        Assert.Empty(large.TailUnits);
    }

    [Fact]
    public void Update_SeededRepeatedVocabularyAgreesOnlyAtTheSamePrefixPosition()
    {
        var rng = new Random(20261208);
        (string Language, string[] Vocab, string Form, string Alternate)[] cases =
        [
            ("en", ["more", "and", "go"], "going to", "gonna"),
            ("vi", ["đi", "về", "nhà"], "hai mươi lăm", "25"),
            ("ja", ["今", "日", "で"], "二十五日", "25日"),
            ("zh", ["去", "来", "园"], "二十五", "25"),
        ];

        for (int sequence = 0; sequence < 2400; sequence++)
        {
            var (language, vocab, form, alternate) = cases[sequence % cases.Length];
            string separator = TextUnits.IsCharacterLanguage(language) ? "" : " ";
            string Render(IEnumerable<string> units) => string.Join(separator, units);

            string[] original = Enumerable.Range(0, rng.Next(6, 12))
                .Select(_ => vocab[rng.Next(vocab.Length)]).ToArray();
            int position = rng.Next(0, original.Length - 1);
            original[position] = form;
            string[] reordered = (string[])original.Clone();
            (reordered[position], reordered[position + 1]) = (reordered[position + 1], reordered[position]);
            string[] rewritten = (string[])original.Clone();
            rewritten[position] = alternate;
            string[] hypotheses =
            [
                Render(original), Render(original),
                Render(original[..^1]), Render(original[..^1]),
                Render(reordered), Render(reordered.Append(vocab[0])),
                Render(rewritten), Render(rewritten.Append(vocab[1])),
                Render(original.Append(vocab[0])), Render(original.Append(vocab[0]).Append(vocab[1])),
            ];

            bool ignoreDiacritics = rng.Next(2) == 0;
            var stabilizer = new HypothesisStabilizer(language, ignoreDiacritics);
            IReadOnlyList<TextUnit> previous = Array.Empty<TextUnit>();
            IReadOnlyList<TextUnit> committed = Array.Empty<TextUnit>();
            string committedText = "";
            for (int step = 0; step < hypotheses.Length; step++)
            {
                string hypothesis = rng.Next(2) == 0
                    ? hypotheses[step].Normalize(NormalizationForm.FormD)
                    : hypotheses[step];
                IReadOnlyList<TextUnit> current = TextUnits.Tokenize(TextNormalizer.Normalize(hypothesis), language);
                bool Same(TextUnit left, TextUnit right) => TextUnits.AreEquivalent(left, right, ignoreDiacritics);
                int agreement = previous.Zip(current).TakeWhile(pair => Same(pair.First, pair.Second)).Count();
                bool extends = agreement > committed.Count && committed.Zip(current).All(pair => Same(pair.First, pair.Second));
                int expectedCount = extends ? agreement : committed.Count;

                var result = stabilizer.Update(hypothesis);
                string context = $"Sequence {sequence}, step {step} ({language}): {hypothesis}";
                Assert.True(result.CommittedUnits.Count == expectedCount, context);
                Assert.StartsWith(committedText, result.Committed, StringComparison.Ordinal);
                Assert.Equal(committed.Select(unit => unit.Text), result.CommittedUnits.Take(committed.Count).Select(unit => unit.Text));
                for (int i = committed.Count; i < result.CommittedUnits.Count; i++)
                {
                    Assert.True(Same(result.CommittedUnits[i], previous[i]), context);
                    Assert.True(Same(result.CommittedUnits[i], current[i]), context);
                }

                AssertTailIsConsistentSuffix(current, result.TailUnits, result.Tail, language, context);
                bool currentStartsWithCommitted = current.Count >= result.CommittedUnits.Count
                    && result.CommittedUnits.Zip(current).All(pair => Same(pair.First, pair.Second));
                if (currentStartsWithCommitted)
                {
                    // Repeated vocabulary beyond an exact prefix is genuine continuation.
                    Assert.Equal(current.Count - result.CommittedUnits.Count, result.TailUnits.Count);
                }
                else
                {
                    Assert.All(result.TailUnits, tailUnit =>
                        Assert.DoesNotContain(result.CommittedUnits, committedUnit => Same(committedUnit, tailUnit)));
                }

                committed = result.CommittedUnits;
                committedText = result.Committed;
                previous = current;
            }
        }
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

                // Invariant 3: every new unit was present at the same prefix position in both hypotheses.
                for (int i = prevCommittedCount; i < result.CommittedUnits.Count; i++)
                {
                    Assert.True(TextUnits.AreEquivalent(prevInputUnits[i], result.CommittedUnits[i]));
                    Assert.True(TextUnits.AreEquivalent(inputUnits[i], result.CommittedUnits[i]));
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
