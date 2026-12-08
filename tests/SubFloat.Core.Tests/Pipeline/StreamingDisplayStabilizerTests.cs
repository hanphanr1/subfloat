using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class StreamingDisplayStabilizerTests
{
    [Fact]
    public void Word_commits_after_two_consecutive_chunks_and_not_among_last_two_words()
    {
        var stabilizer = new StreamingDisplayStabilizer();

        // Opening lone word surfaces immediately (never leaves an empty segment blank); once >= 2 words exist,
        // the newest hypothesis word stays held until followed by another word or unchanged 1 chunk.
        DisplayStabilizerSnapshot s1 = stabilizer.Update("Good");
        Assert.Equal((string.Empty, "Good", 0), (s1.Committed, s1.Tail, s1.CommittedWordCount));
        Assert.False(stabilizer.HasHeldTailWord);

        DisplayStabilizerSnapshot s2 = stabilizer.Update("Good evening");
        Assert.Equal((string.Empty, "Good", 0), (s2.Committed, s2.Tail, s2.CommittedWordCount));
        Assert.True(stabilizer.HasHeldTailWord);

        DisplayStabilizerSnapshot s3 = stabilizer.Update("Good evening every");
        Assert.Equal(("Good", "evening", 1), (s3.Committed, s3.Tail, s3.CommittedWordCount));

        DisplayStabilizerSnapshot s4 = stabilizer.Update("Good evening every one");
        Assert.Equal(("Good evening", "every", 2), (s4.Committed, s4.Tail, s4.CommittedWordCount));

        // One unchanged chunk releases the held last word ("one").
        DisplayStabilizerSnapshot s5 = stabilizer.Update("Good evening every one");
        Assert.Equal(("Good evening", "every one", 2), (s5.Committed, s5.Tail, s5.CommittedWordCount));
        Assert.False(stabilizer.HasHeldTailWord);
    }

    [Fact]
    public void Word_completion_hold_hides_growing_half_word_and_releases_stable_word_within_one_chunk()
    {
        var stabilizer = new StreamingDisplayStabilizer();

        // Growing half-word "artific" is never displayed when next chunk completes it to "artificial".
        DisplayStabilizerSnapshot s1 = stabilizer.Update("Sure artific");
        Assert.Equal("Sure", s1.Tail);
        Assert.DoesNotContain("artific", s1.Tail, StringComparison.Ordinal);

        DisplayStabilizerSnapshot s2 = stabilizer.Update("Sure artificial");
        Assert.Equal("Sure", s2.Tail);
        Assert.False(s2.Changed);

        // Once another word follows, "artificial" appears while the new last word "intelligence" is held.
        DisplayStabilizerSnapshot s3 = stabilizer.Update("Sure artificial intelligence");
        Assert.Equal("Sure", s3.Committed);
        Assert.Equal("artificial", s3.Tail);
        Assert.True(stabilizer.HasHeldTailWord);

        // One unchanged chunk releases the stable last word "intelligence".
        DisplayStabilizerSnapshot s4 = stabilizer.Update("Sure artificial intelligence");
        Assert.Equal("Sure", s4.Committed);
        Assert.Equal("artificial intelligence", s4.Tail);
        Assert.True(s4.Changed);
        Assert.False(stabilizer.HasHeldTailWord);

        // BuildFinalText always includes a held last word immediately at endpoint.
        DisplayStabilizerSnapshot s5 = stabilizer.Update("Sure artificial intelligence today");
        Assert.True(stabilizer.HasHeldTailWord);
        Assert.Equal("Sure artificial intelligence today", stabilizer.BuildFinalText("Sure artificial intelligence today"));
    }

    [Fact]
    public void Blank_segment_never_holds_lone_opening_word_so_first_word_surfaces_immediately()
    {
        var stabilizer = new StreamingDisplayStabilizer();

        // Chunk 1: lone opening word surfaces immediately to preserve ~320 ms first-word TTFT.
        DisplayStabilizerSnapshot c1 = stabilizer.Update("Artific");
        Assert.Equal("Artific", c1.Tail);
        Assert.False(stabilizer.HasHeldTailWord);

        // Chunk 2: lone growing word updates without blanking the segment.
        DisplayStabilizerSnapshot c2 = stabilizer.Update("Artificial");
        Assert.Equal("Artificial", c2.Tail);
        Assert.False(stabilizer.HasHeldTailWord);

        // Chunk 3: once a second word arrives, the newest word is held until stable.
        DisplayStabilizerSnapshot c3 = stabilizer.Update("Artificial intel");
        Assert.Equal("Artificial", c3.Tail);
        Assert.True(stabilizer.HasHeldTailWord);
    }

    [Fact]
    public void Committed_word_never_changes_when_beam_revises_earlier_word()
    {
        var stabilizer = new StreamingDisplayStabilizer();

        stabilizer.Update("Two");
        stabilizer.Update("Two pools");
        DisplayStabilizerSnapshot s3 = stabilizer.Update("Two pools of");
        Assert.Equal("Two", s3.Committed);

        DisplayStabilizerSnapshot s4 = stabilizer.Update("Two pools of water");
        Assert.Equal("Two pools", s4.Committed);

        // Beam revises already-committed "pools" -> "people" while continuing speech ("here" held until next chunk).
        DisplayStabilizerSnapshot s5 = stabilizer.Update("Two people of water here");
        Assert.StartsWith("Two pools", s5.Committed, StringComparison.Ordinal);
        Assert.Equal("Two pools of", s5.Committed);
        Assert.Equal("water", s5.Tail);
    }

    [Fact]
    public void Tail_never_exceeds_three_words_even_on_multi_word_burst()
    {
        var stabilizer = new StreamingDisplayStabilizer();

        DisplayStabilizerSnapshot burst = stabilizer.Update("One two three four five six");
        string[] tailWords = burst.Tail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(tailWords.Length <= StreamingDisplayStabilizer.MaxTailWords);
        Assert.Equal("One two three", burst.Committed);
        Assert.Equal("four five", burst.Tail);

        // Releasing the held last word on an unchanged chunk must NOT prematurely commit provisional tail words
        // (LocalAgreement-2 requires two distinct decoded hypotheses) and still keeps tail <= 3 words.
        DisplayStabilizerSnapshot settled = stabilizer.Update("One two three four five six");
        Assert.Equal("One two three", settled.Committed);
        Assert.Equal("four five six", settled.Tail);
        Assert.False(settled.CommittedGrew);
        Assert.True(settled.Changed);
    }

    [Fact]
    public void Unchanged_chunk_allocates_zero_bytes()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("Hello world from");
        stabilizer.Update("Hello world from streaming");
        string repeated = "Hello world from streaming engine";
        stabilizer.Update(repeated);
        // First unchanged chunk releases the held last word ("engine"); all subsequent unchanged chunks allocate 0 bytes.
        DisplayStabilizerSnapshot released = stabilizer.Update(repeated);
        Assert.True(released.Changed);
        Assert.False(stabilizer.HasHeldTailWord);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            DisplayStabilizerSnapshot snap = stabilizer.Update(repeated);
            Assert.False(snap.Changed);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Committed_formatting_allows_case_and_punctuation_only_and_rejects_word_rewrites()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("we use docker and");
        DisplayStabilizerSnapshot snap = stabilizer.Update("we use docker and kubernetes today");
        Assert.Equal("we use docker and", snap.Committed);

        Assert.True(stabilizer.TryApplyCommittedFormatting("We use Docker, and"));
        Assert.Equal("We use Docker, and", stabilizer.CommittedText);

        // Word replacement must be rejected.
        Assert.False(stabilizer.TryApplyCommittedFormatting("We use Podman, and"));
        Assert.Equal("We use Docker, and", stabilizer.CommittedText);

        // Word count change must be rejected.
        Assert.False(stabilizer.TryApplyCommittedFormatting("We use Docker"));
        Assert.Equal("We use Docker, and", stabilizer.CommittedText);
    }

    [Fact]
    public void BuildFinalText_preserves_locked_committed_words_and_appends_flushed_tail()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("Two");
        stabilizer.Update("Two pools");
        stabilizer.Update("Two pools of");
        stabilizer.Update("Two pools of water");
        Assert.Equal("Two pools", stabilizer.CommittedText);

        // Even if the final hypothesis revises an already-committed word ("pools" -> "people"),
        // BuildFinalText preserves committed words and takes only the flushed tail beyond CommittedWordCount.
        string final = stabilizer.BuildFinalText("Two people of clear water");
        Assert.Equal("Two pools of clear water", final);
    }

    [Fact]
    public void Beam_merge_inside_committed_region_never_drops_or_duplicates_subsequent_words()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("The A I model is");
        DisplayStabilizerSnapshot beforeMerge = stabilizer.Update("The A I model is very fast");
        Assert.Equal("The A I model is", beforeMerge.Committed);
        Assert.Equal("very", beforeMerge.Tail);

        // Beam merges "A I" -> "AI" inside the committed region while appending "today".
        DisplayStabilizerSnapshot afterMerge = stabilizer.Update("The AI model is very fast today");
        Assert.Equal("The A I model is very", afterMerge.Committed);
        Assert.Equal("fast", afterMerge.Tail);

        // Endpoint final preserves committed prefix and appends only the aligned remaining tail ("fast today and").
        string final = stabilizer.BuildFinalText("The AI model is very fast today and");
        Assert.Equal("The A I model is very fast today and", final);
    }

    [Fact]
    public void Beam_split_inside_committed_region_never_duplicates_or_drops_subsequent_words()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("Use postgres for");
        DisplayStabilizerSnapshot beforeSplit = stabilizer.Update("Use postgres for the data");
        Assert.Equal("Use postgres for", beforeSplit.Committed);
        Assert.Equal("the", beforeSplit.Tail);

        // Beam splits "postgres" -> "post gres" inside the committed region while appending "now".
        DisplayStabilizerSnapshot afterSplit = stabilizer.Update("Use post gres for the data now");
        Assert.Equal("Use postgres for the", afterSplit.Committed);
        Assert.Equal("data", afterSplit.Tail);

        // Endpoint final must not duplicate "for" or drop any tail word.
        string final = stabilizer.BuildFinalText("Use post gres for the data now please");
        Assert.Equal("Use postgres for the data now please", final);
    }

    [Fact]
    public void Long_utterance_with_early_merge_and_late_split_stays_aligned_beyond_window()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        string[] words =
        [
            "We", "built", "an", "A", "I", "pipeline", "for", "live", "caption", "streaming",
            "across", "twenty", "different", "audio", "channels", "using", "postgres", "and",
            "local", "models", "without", "dropping", "any", "spoken", "words",
        ];

        for (int len = 1; len <= 20; len++)
        {
            stabilizer.Update(string.Join(' ', words.Take(len)));
        }

        // Now committed > 12 words; beam merges early "A I" -> "AI" and splits late "postgres" -> "post gres".
        string revised = "We built an AI pipeline for live caption streaming across twenty different audio channels using post gres and local models without dropping any spoken words";
        DisplayStabilizerSnapshot snap = stabilizer.Update(revised);
        Assert.StartsWith("We built an A I pipeline", snap.Committed, StringComparison.Ordinal);

        string final = stabilizer.BuildFinalText(revised + " today");
        const string expectedFinal =
            "We built an A I pipeline for live caption streaming across twenty different audio channels using postgres and local models without dropping any spoken words today";
        Assert.Equal(expectedFinal, final);
        Assert.Equal(DeSpace(revised + " today"), DeSpace(final));
    }

    [Fact]
    public void Boundary_merge_of_last_committed_word_and_first_tail_word_never_drops_suffix()
    {
        // Case 1: live update after boundary merge, then final.
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("so we use post gres");
        DisplayStabilizerSnapshot beforeMerge = stabilizer.Update("so we use post gres for");
        Assert.Equal("so we use post", beforeMerge.Committed);
        Assert.Equal("gres", beforeMerge.Tail);

        DisplayStabilizerSnapshot afterMerge = stabilizer.Update("so we use postgres for it");
        Assert.StartsWith("so we use post", afterMerge.Committed, StringComparison.Ordinal);
        Assert.Equal("so we use postgres", afterMerge.Committed);
        Assert.Equal("for", afterMerge.Tail);
        Assert.False(afterMerge.TailAttached);
        Assert.Equal(DeSpace("so we use postgres for"), DeSpace(Combine(afterMerge)));

        string final = stabilizer.BuildFinalText("so we use postgres for it now");
        Assert.Equal("so we use postgres for it now", final);
        Assert.Equal(DeSpace("so we use postgres for it now"), DeSpace(final));

        // Case 2: endpoint final arrives directly on the boundary merge without an intervening update.
        var direct = new StreamingDisplayStabilizer();
        direct.Update("so we use post gres");
        DisplayStabilizerSnapshot pre = direct.Update("so we use post gres for");
        Assert.Equal("so we use post", pre.Committed);
        Assert.Equal("gres", pre.Tail);

        string directFinal = direct.BuildFinalText("so we use postgres for it now");
        Assert.StartsWith("so we use post", directFinal, StringComparison.Ordinal);
        Assert.Equal("so we use postgres for it now", directFinal);
        Assert.Equal(DeSpace("so we use postgres for it now"), DeSpace(directFinal));

        // Case 3: earlier substitution inside committed forces the banded DP fallback alongside a boundary merge.
        var dpBoundary = new StreamingDisplayStabilizer();
        dpBoundary.Update("Two pools of post gres");
        DisplayStabilizerSnapshot preDp = dpBoundary.Update("Two pools of post gres for");
        Assert.Equal("Two pools of post", preDp.Committed);
        Assert.Equal("gres", preDp.Tail);

        DisplayStabilizerSnapshot postDp = dpBoundary.Update("Two people of postgres for it");
        Assert.Equal("Two pools of postgres", postDp.Committed);
        Assert.Equal("for", postDp.Tail);
        Assert.Equal("Two pools of postgres for it now", dpBoundary.BuildFinalText("Two people of postgres for it now"));
    }

    [Fact]
    public void Buzz_word_boundary_merge_glues_suffix_with_no_space_in_partial_and_final()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("we heard a buzz today");
        DisplayStabilizerSnapshot before = stabilizer.Update("we heard a buzz today ok");
        Assert.Equal("we heard a buzz", before.Committed);
        Assert.Equal("today", before.Tail);
        Assert.False(before.TailAttached);

        // Beam merges committed "buzz" with tail suffix "word" -> "buzzword"; after one unchanged chunk (or a following word),
        // the suffix surfaces attached with no space.
        stabilizer.Update("we heard a buzzword");
        DisplayStabilizerSnapshot merged = stabilizer.Update("we heard a buzzword");
        Assert.Equal("we heard a buzz", merged.Committed);
        Assert.Equal("word", merged.Tail);
        Assert.True(merged.TailAttached);
        Assert.StartsWith(before.Committed, merged.Committed, StringComparison.Ordinal);
        Assert.Equal("we heard a buzzword", Combine(merged));

        // Final also glues "word" directly onto "buzz" without inserting a space.
        string final = stabilizer.BuildFinalText("we heard a buzzword now");
        Assert.StartsWith(before.Committed, final, StringComparison.Ordinal);
        Assert.Equal("we heard a buzzword now", final);
    }

    [Fact]
    public void Boundary_merge_onto_punctuated_committed_word_never_glues_suffix_across_punctuation()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("we heard a buzz today");
        DisplayStabilizerSnapshot before = stabilizer.Update("we heard a buzz today ok");
        Assert.Equal("we heard a buzz", before.Committed);

        // Punctuator adds trailing comma onto committed "buzz" -> "buzz,".
        Assert.True(stabilizer.TryApplyCommittedFormatting("we heard a buzz,"));
        Assert.Equal("we heard a buzz,", stabilizer.CommittedText);

        // Beam merges "buzz" + "word" -> "buzzword"; must NEVER glue "word" onto "buzz," to produce "buzz,word".
        DisplayStabilizerSnapshot snap1 = stabilizer.Update("we heard a buzzword x z");
        Assert.False(snap1.TailAttached);
        Assert.DoesNotContain("buzz,word", snap1.Committed, StringComparison.Ordinal);
        Assert.DoesNotContain("buzz,word", Combine(snap1), StringComparison.Ordinal);
        Assert.Equal("we heard a buzz, word x", Combine(snap1));

        DisplayStabilizerSnapshot snap2 = stabilizer.Update("we heard a buzzword x z y");
        Assert.False(snap2.TailAttached);
        Assert.DoesNotContain("buzz,word", snap2.Committed, StringComparison.Ordinal);
        Assert.DoesNotContain("buzz,word", Combine(snap2), StringComparison.Ordinal);
        Assert.Equal("we heard a buzz, word x z", Combine(snap2));

        // Direct finalization on a punctuated committed boundary must also space-separate the suffix.
        var direct = new StreamingDisplayStabilizer();
        direct.Update("we heard a buzz today");
        direct.Update("we heard a buzz today ok");
        Assert.True(direct.TryApplyCommittedFormatting("we heard a buzz,"));
        string directFinal = direct.BuildFinalText("we heard a buzzword now");
        Assert.DoesNotContain("buzz,word", directFinal, StringComparison.Ordinal);
        Assert.Equal("we heard a buzz, word now", directFinal);
    }

    [Theory]
    [InlineData("welcome here every", "one", "everyone", "today")]
    [InlineData("not waiting any", "more", "anymore", "please")]
    [InlineData("we found some", "thing", "something", "useful")]
    public void Common_english_boundary_merges_preserve_all_characters_and_never_rewrite_committed(
        string committedPrefix,
        string firstTailWord,
        string mergedWord,
        string nextWord)
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update($"{committedPrefix} {firstTailWord}");
        DisplayStabilizerSnapshot before = stabilizer.Update($"{committedPrefix} {firstTailWord} now");
        Assert.Equal(committedPrefix, before.Committed);
        Assert.Equal(firstTailWord, before.Tail);

        string[] prefixParts = committedPrefix.Split(' ');
        string beforeLast = string.Join(' ', prefixParts[..^1]);
        string mergedHyp = $"{beforeLast} {mergedWord} now {nextWord}";
        stabilizer.Update(mergedHyp);
        DisplayStabilizerSnapshot after = stabilizer.Update(mergedHyp);
        Assert.StartsWith(committedPrefix, after.Committed, StringComparison.Ordinal);
        Assert.Equal(DeSpace(mergedHyp), DeSpace(Combine(after)));

        string finalHyp = $"{mergedHyp} ok";
        string final = stabilizer.BuildFinalText(finalHyp);
        Assert.StartsWith(after.Committed, final, StringComparison.Ordinal);
        Assert.Equal(DeSpace(finalHyp), DeSpace(final));
    }

    [Fact]
    public void Three_way_interior_and_boundary_merges_and_splits_preserve_all_characters()
    {
        // 3->1 interior merge: "epsilon beta theta" -> "epsilonbetatheta".
        var interior = new StreamingDisplayStabilizer();
        interior.Update("start epsilon beta theta end");
        DisplayStabilizerSnapshot preInterior = interior.Update("start epsilon beta theta end next");
        Assert.Equal("start epsilon beta theta", preInterior.Committed);
        Assert.Equal("end", preInterior.Tail);

        interior.Update("start epsilonbetatheta end next done");
        DisplayStabilizerSnapshot postInterior = interior.Update("start epsilonbetatheta end next done");
        Assert.StartsWith("start epsilon beta theta", postInterior.Committed, StringComparison.Ordinal);
        Assert.Equal(DeSpace("start epsilonbetatheta end next done"), DeSpace(Combine(postInterior)));
        string interiorFinal = interior.BuildFinalText("start epsilonbetatheta end next done now");
        Assert.Equal("start epsilon beta theta end next done now", interiorFinal);
        Assert.Equal(DeSpace("start epsilonbetatheta end next done now"), DeSpace(interiorFinal));

        // 3->1 boundary merge: committed ends with "a b", tail starts with "c", beam merges to "abc".
        var boundary = new StreamingDisplayStabilizer();
        boundary.Update("prefix a b c");
        DisplayStabilizerSnapshot preBoundary = boundary.Update("prefix a b c d");
        Assert.Equal("prefix a b", preBoundary.Committed);
        Assert.Equal("c", preBoundary.Tail);

        boundary.Update("prefix abc d e");
        DisplayStabilizerSnapshot postBoundary = boundary.Update("prefix abc d e");
        Assert.StartsWith("prefix a b", postBoundary.Committed, StringComparison.Ordinal);
        Assert.Equal(DeSpace("prefix abc d e"), DeSpace(Combine(postBoundary)));
        string boundaryFinal = boundary.BuildFinalText("prefix abc d e f");
        Assert.Equal("prefix a bc d e f", boundaryFinal);
        Assert.Equal(DeSpace("prefix abc d e f"), DeSpace(boundaryFinal));

        // 1->3 interior split: "alphabetagamma" -> "alpha beta gamma".
        var split = new StreamingDisplayStabilizer();
        split.Update("use alphabetagamma here");
        DisplayStabilizerSnapshot preSplit = split.Update("use alphabetagamma here now");
        Assert.Equal("use alphabetagamma", preSplit.Committed);
        Assert.Equal("here", preSplit.Tail);

        split.Update("use alpha beta gamma here now please");
        DisplayStabilizerSnapshot postSplit = split.Update("use alpha beta gamma here now please");
        Assert.StartsWith("use alphabetagamma", postSplit.Committed, StringComparison.Ordinal);
        Assert.Equal(DeSpace("use alpha beta gamma here now please"), DeSpace(Combine(postSplit)));
        string splitFinal = split.BuildFinalText("use alpha beta gamma here now please ok");
        Assert.Equal("use alphabetagamma here now please ok", splitFinal);
        Assert.Equal(DeSpace("use alpha beta gamma here now please ok"), DeSpace(splitFinal));
    }

    [Theory]
    [InlineData(133742, false)]
    [InlineData(133743, true)]
    public void Fixed_seed_randomized_interior_and_boundary_merges_and_splits_preserve_exact_character_content(
        int seed,
        bool repeatedVocab)
    {
        var rng = new Random(seed);
        string[] vocab = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa"];
        var stabilizer = new StreamingDisplayStabilizer();

        for (int segment = 0; segment < 500; segment++)
        {
            stabilizer.Reset();
            var hypothesis = new List<string>();
            var lockedCommitted = new List<string>();
            string lockedCommittedText = string.Empty;
            int nextUnique = 0;

            for (int step = 0; step < 25; step++)
            {
                int add = rng.Next(0, 4);
                for (int k = 0; k < add && hypothesis.Count < 45; k++)
                {
                    string word = repeatedVocab
                        ? vocab[rng.Next(4)]
                        : vocab[rng.Next(vocab.Length)] + nextUnique++.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    hypothesis.Add(word);
                }

                // Inject realistic interior and boundary merges (2->1 and 3->1) and splits (1->2 and 1->3).
                double roll = rng.NextDouble();
                if (hypothesis.Count >= 3 && lockedCommitted.Count >= 1 && roll < 0.25)
                {
                    // Choose an index that hits either inside committed or right across the committed/tail boundary.
                    int maxIdx = Math.Min(lockedCommitted.Count, hypothesis.Count - 2);
                    int idx = rng.Next(0, maxIdx + 1);
                    if (hypothesis[idx].Length + hypothesis[idx + 1].Length <= 24)
                    {
                        hypothesis[idx] = hypothesis[idx] + hypothesis[idx + 1];
                        hypothesis.RemoveAt(idx + 1);
                    }
                }
                else if (hypothesis.Count >= 4 && lockedCommitted.Count >= 2 && roll < 0.35)
                {
                    // 3->1 merge (interior or boundary).
                    int maxIdx = Math.Min(lockedCommitted.Count, hypothesis.Count - 3);
                    int idx = rng.Next(0, maxIdx + 1);
                    if (hypothesis[idx].Length + hypothesis[idx + 1].Length + hypothesis[idx + 2].Length <= 28)
                    {
                        hypothesis[idx] = hypothesis[idx] + hypothesis[idx + 1] + hypothesis[idx + 2];
                        hypothesis.RemoveRange(idx + 1, 2);
                    }
                }
                else if (hypothesis.Count >= 3 && lockedCommitted.Count >= 1 && hypothesis.Count < 43 && roll < 0.55)
                {
                    // 1->2 split inside committed or at boundary.
                    int maxIdx = Math.Min(lockedCommitted.Count, hypothesis.Count - 1);
                    int idx = rng.Next(0, maxIdx + 1);
                    string w = hypothesis[idx];
                    if (w.Length >= 4)
                    {
                        int mid = w.Length / 2;
                        hypothesis[idx] = w[..mid];
                        hypothesis.Insert(idx + 1, w[mid..]);
                    }
                }

                string text = string.Join(' ', hypothesis);
                DisplayStabilizerSnapshot snap = stabilizer.Update(text);

                string[] committedWords = snap.Committed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string[] tailWords = snap.Tail.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                // Invariant 1: tail <= 3 words.
                Assert.True(tailWords.Length <= StreamingDisplayStabilizer.MaxTailWords);

                // Invariant 2: committed is strictly monotonic and append-only by character prefix (zero rewrites;
                // a boundary-glued suffix may append directly onto the last committed word with no space).
                Assert.StartsWith(lockedCommittedText, snap.Committed, StringComparison.Ordinal);
                Assert.True(committedWords.Length >= lockedCommitted.Count);
                for (int i = 0; i < lockedCommitted.Count - 1; i++)
                {
                    Assert.Equal(lockedCommitted[i], committedWords[i]);
                }

                if (lockedCommitted.Count > 0)
                {
                    Assert.StartsWith(lockedCommitted[^1], committedWords[lockedCommitted.Count - 1], StringComparison.Ordinal);
                    lockedCommitted[^1] = committedWords[lockedCommitted.Count - 1];
                }

                for (int i = lockedCommitted.Count; i < committedWords.Length; i++)
                {
                    lockedCommitted.Add(committedWords[i]);
                }

                lockedCommittedText = snap.Committed;

                // Invariant 3: live displayed character content equals hypothesis (excluding the held last word while growing).
                string combined = DeSpace(Combine(snap));
                if (stabilizer.HasHeldTailWord && hypothesis.Count > 0)
                {
                    Assert.StartsWith(combined, DeSpace(text), StringComparison.Ordinal);
                }
                else
                {
                    Assert.Equal(DeSpace(text), combined);
                }
            }

            if (lockedCommitted.Count > 0)
            {
                string fullHyp = string.Join(' ', hypothesis);
                string final = stabilizer.BuildFinalText(fullHyp);
                Assert.StartsWith(lockedCommittedText, final, StringComparison.Ordinal);
                Assert.Equal(DeSpace(fullHyp), DeSpace(final));
            }
        }
    }

    [Fact]
    public void Fixed_seed_randomized_revisions_with_substitutions_never_rewrite_committed_prefix()
    {
        var rng = new Random(99123);
        string[] vocab = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa"];
        var stabilizer = new StreamingDisplayStabilizer();

        for (int segment = 0; segment < 40; segment++)
        {
            stabilizer.Reset();
            var hypothesis = new List<string>();
            var lockedCommitted = new List<string>();
            string lockedCommittedText = string.Empty;
            int nextUnique = 0;

            for (int step = 0; step < 30; step++)
            {
                int add = rng.Next(0, 4);
                for (int k = 0; k < add && hypothesis.Count < 45; k++)
                {
                    hypothesis.Add(vocab[rng.Next(vocab.Length)] + nextUnique++.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                double roll = rng.NextDouble();
                if (hypothesis.Count >= 4 && lockedCommitted.Count >= 3 && roll < 0.15)
                {
                    int idx = rng.Next(0, Math.Min(lockedCommitted.Count - 1, hypothesis.Count - 2));
                    hypothesis[idx] = hypothesis[idx] + hypothesis[idx + 1];
                    hypothesis.RemoveAt(idx + 1);
                }
                else if (hypothesis.Count >= 4 && lockedCommitted.Count >= 2 && hypothesis.Count < 44 && roll < 0.30)
                {
                    int idx = rng.Next(0, Math.Min(lockedCommitted.Count, hypothesis.Count - 1));
                    string w = hypothesis[idx];
                    if (w.Length >= 4)
                    {
                        int mid = w.Length / 2;
                        hypothesis[idx] = w[..mid];
                        hypothesis.Insert(idx + 1, w[mid..]);
                    }
                }
                else if (hypothesis.Count > 0 && roll < 0.45)
                {
                    int idx = rng.Next(hypothesis.Count);
                    hypothesis[idx] = vocab[rng.Next(vocab.Length)] + "r";
                }

                string text = string.Join(' ', hypothesis);
                DisplayStabilizerSnapshot snap = stabilizer.Update(text);

                string[] committedWords = snap.Committed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string[] tailWords = snap.Tail.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                Assert.True(tailWords.Length <= StreamingDisplayStabilizer.MaxTailWords);
                Assert.StartsWith(lockedCommittedText, snap.Committed, StringComparison.Ordinal);
                Assert.True(committedWords.Length >= lockedCommitted.Count);
                for (int i = 0; i < lockedCommitted.Count - 1; i++)
                {
                    Assert.Equal(lockedCommitted[i], committedWords[i]);
                }

                if (lockedCommitted.Count > 0)
                {
                    Assert.StartsWith(lockedCommitted[^1], committedWords[lockedCommitted.Count - 1], StringComparison.Ordinal);
                    lockedCommitted[^1] = committedWords[lockedCommitted.Count - 1];
                }

                for (int i = lockedCommitted.Count; i < committedWords.Length; i++)
                {
                    lockedCommitted.Add(committedWords[i]);
                }

                lockedCommittedText = snap.Committed;
            }

            if (lockedCommitted.Count > 0)
            {
                string final = stabilizer.BuildFinalText(string.Join(' ', hypothesis));
                Assert.StartsWith(lockedCommittedText, final, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Committed_formatting_freezes_words_older_than_format_window_of_four()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("one two three four five six");
        stabilizer.Update("one two three four five six seven eight nine");
        // Committed: 6 words ("one two three four five six"); frozen = indices 0..1 ("one two"), unfrozen = indices 2..5.
        Assert.Equal(6, stabilizer.CommittedWordCount);
        Assert.Equal(2, stabilizer.FrozenWordCount);

        // Attempt to mutate ALL 6 words; only the last 4 (indices 2..5) may accept formatting changes.
        Assert.True(stabilizer.TryApplyCommittedFormatting("One, Two! Three, Four. Five, Six"));
        Assert.Equal("one two Three, Four. Five, Six", stabilizer.CommittedText);

        // Changing ONLY frozen words returns false and leaves CommittedText untouched.
        Assert.False(stabilizer.TryApplyCommittedFormatting("ONE TWO Three, Four. Five, Six"));
        Assert.Equal("one two Three, Four. Five, Six", stabilizer.CommittedText);
    }

    [Fact]
    public void Format_changes_per_committed_word_stay_at_most_one_with_formatting_freeze_seeded()
    {
        var rng = new Random(20261208);
        var stabilizer = new StreamingDisplayStabilizer();
        string[] words = Enumerable.Range(0, 40).Select(static i => $"word{i}").ToArray();

        string[] lastObserved = new string[words.Length];
        int totalFormatChanges = 0;
        int lastFormattedCount = 0;

        for (int n = 1; n <= words.Length; n++)
        {
            DisplayStabilizerSnapshot snap = stabilizer.Update(string.Join(' ', words.Take(n)));
            int count = snap.CommittedWordCount;
            if (count == 0)
            {
                continue;
            }

            string[] currentCommitted = snap.Committed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < count; i++)
            {
                lastObserved[i] ??= currentCommitted[i];
            }

            // Apply formatting on prefix-commit cadence (every >= 3 new committed words, simulating noisy punctuator).
            if (count - lastFormattedCount >= 3)
            {
                lastFormattedCount = count;
                int freezeEnd = stabilizer.FrozenWordCount;
                string[] mutated = new string[count - freezeEnd];
                for (int i = 0; i < mutated.Length; i++)
                {
                    string baseWord = words[freezeEnd + i];
                    bool cap = rng.Next(2) == 0;
                    bool comma = rng.Next(3) == 0;
                    mutated[i] = (cap ? char.ToUpperInvariant(baseWord[0]) + baseWord[1..] : baseWord) + (comma ? "," : string.Empty);
                }

                stabilizer.TryApplyCommittedSuffixFormatting(freezeEnd, string.Join(' ', mutated));
                string[] after = stabilizer.CommittedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                for (int i = 0; i < count; i++)
                {
                    if (!string.Equals(lastObserved[i], after[i], StringComparison.Ordinal))
                    {
                        Assert.True(i >= freezeEnd, $"Frozen word at index {i} (< {freezeEnd}) mutated from '{lastObserved[i]}' to '{after[i]}'.");
                        totalFormatChanges++;
                        lastObserved[i] = after[i];
                    }
                }
            }
        }

        double changesPerCommittedWord = (double)totalFormatChanges / stabilizer.CommittedWordCount;
        Assert.True(
            changesPerCommittedWord <= 1.0,
            $"Expected <= 1.0 format changes per committed word, got {changesPerCommittedWord:F2} ({totalFormatChanges}/{stabilizer.CommittedWordCount}).");
    }

    private static string Combine(DisplayStabilizerSnapshot snap) =>
        string.IsNullOrEmpty(snap.Committed)
            ? snap.Tail
            : string.IsNullOrEmpty(snap.Tail)
                ? snap.Committed
                : snap.TailAttached
                    ? string.Concat(snap.Committed, snap.Tail)
                    : string.Concat(snap.Committed, " ", snap.Tail);

    private static string DeSpace(string text) => text.Replace(" ", string.Empty, StringComparison.Ordinal);
}
