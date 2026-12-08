using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class StreamingDisplayStabilizerTests
{
    [Fact]
    public void Word_commits_after_two_consecutive_chunks_and_not_among_last_two_words()
    {
        var stabilizer = new StreamingDisplayStabilizer();

        DisplayStabilizerSnapshot s1 = stabilizer.Update("Good");
        Assert.Equal((string.Empty, "Good", 0), (s1.Committed, s1.Tail, s1.CommittedWordCount));

        DisplayStabilizerSnapshot s2 = stabilizer.Update("Good evening");
        Assert.Equal((string.Empty, "Good evening", 0), (s2.Committed, s2.Tail, s2.CommittedWordCount));

        DisplayStabilizerSnapshot s3 = stabilizer.Update("Good evening every");
        Assert.Equal(("Good", "evening every", 1), (s3.Committed, s3.Tail, s3.CommittedWordCount));

        DisplayStabilizerSnapshot s4 = stabilizer.Update("Good evening every one");
        Assert.Equal(("Good evening", "every one", 2), (s4.Committed, s4.Tail, s4.CommittedWordCount));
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

        // Beam revises already-committed "pools" -> "people" while continuing speech.
        DisplayStabilizerSnapshot s5 = stabilizer.Update("Two people of water here");
        Assert.StartsWith("Two pools", s5.Committed, StringComparison.Ordinal);
        Assert.Equal("Two pools of", s5.Committed);
        Assert.Equal("water here", s5.Tail);
    }

    [Fact]
    public void Tail_never_exceeds_three_words_even_on_multi_word_burst()
    {
        var stabilizer = new StreamingDisplayStabilizer();

        DisplayStabilizerSnapshot burst = stabilizer.Update("One two three four five six");
        string[] tailWords = burst.Tail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(tailWords.Length <= StreamingDisplayStabilizer.MaxTailWords);
        Assert.Equal("One two three", burst.Committed);
        Assert.Equal("four five six", burst.Tail);
    }

    [Fact]
    public void Unchanged_chunk_allocates_zero_bytes()
    {
        var stabilizer = new StreamingDisplayStabilizer();
        stabilizer.Update("Hello world from");
        stabilizer.Update("Hello world from streaming");
        string repeated = "Hello world from streaming engine";
        stabilizer.Update(repeated);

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
        Assert.Equal("very fast", beforeMerge.Tail);

        // Beam merges "A I" -> "AI" inside the committed region while appending "today".
        DisplayStabilizerSnapshot afterMerge = stabilizer.Update("The AI model is very fast today");
        Assert.Equal("The A I model is very", afterMerge.Committed);
        Assert.Equal("fast today", afterMerge.Tail);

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
        Assert.Equal("the data", beforeSplit.Tail);

        // Beam splits "postgres" -> "post gres" inside the committed region while appending "now".
        DisplayStabilizerSnapshot afterSplit = stabilizer.Update("Use post gres for the data now");
        Assert.Equal("Use postgres for the", afterSplit.Committed);
        Assert.Equal("data now", afterSplit.Tail);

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
        Assert.Contains("without dropping any spoken words today", final, StringComparison.Ordinal);
        Assert.DoesNotContain("and and", final, StringComparison.Ordinal);
        Assert.DoesNotContain("words words", final, StringComparison.Ordinal);
    }

    [Fact]
    public void Fixed_seed_randomized_revisions_with_merges_and_splits_never_rewrite_drop_or_duplicate_words()
    {
        var rng = new Random(133742);
        string[] vocab = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa"];
        var stabilizer = new StreamingDisplayStabilizer();

        for (int segment = 0; segment < 40; segment++)
        {
            stabilizer.Reset();
            var hypothesis = new List<string>();
            var lockedCommitted = new List<string>();
            int nextUnique = 0;

            for (int step = 0; step < 30; step++)
            {
                // Append 0..3 new words (unique numbered tokens at the end let us assert zero drops/dupes on merges/splits).
                int add = rng.Next(0, 4);
                for (int k = 0; k < add && hypothesis.Count < 45; k++)
                {
                    hypothesis.Add(vocab[rng.Next(vocab.Length)] + nextUnique++.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                // Inject realistic beam events inside the hypothesis: substitution, 2->1 merge, or 1->2 split.
                double roll = rng.NextDouble();
                if (hypothesis.Count >= 4 && lockedCommitted.Count >= 3 && roll < 0.15)
                {
                    // Merge two adjacent words inside the committed prefix.
                    int idx = rng.Next(0, Math.Min(lockedCommitted.Count - 1, hypothesis.Count - 2));
                    hypothesis[idx] = hypothesis[idx] + hypothesis[idx + 1];
                    hypothesis.RemoveAt(idx + 1);
                }
                else if (hypothesis.Count >= 4 && lockedCommitted.Count >= 2 && hypothesis.Count < 44 && roll < 0.30)
                {
                    // Split a word >= 4 chars inside the committed prefix.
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

                // Invariant 1: tail <= 3 words.
                Assert.True(tailWords.Length <= StreamingDisplayStabilizer.MaxTailWords);

                // Invariant 2: committed word count is strictly monotonic and every previously committed word is untouched.
                Assert.True(committedWords.Length >= lockedCommitted.Count);
                for (int i = 0; i < lockedCommitted.Count; i++)
                {
                    Assert.Equal(lockedCommitted[i], committedWords[i]);
                }

                for (int i = lockedCommitted.Count; i < committedWords.Length; i++)
                {
                    lockedCommitted.Add(committedWords[i]);
                }
            }

            // Invariant 3: BuildFinalText starts with all committed words verbatim.
            if (lockedCommitted.Count > 0)
            {
                string final = stabilizer.BuildFinalText(string.Join(' ', hypothesis));
                Assert.StartsWith(string.Join(' ', lockedCommitted), final, StringComparison.Ordinal);
            }
        }
    }
}
