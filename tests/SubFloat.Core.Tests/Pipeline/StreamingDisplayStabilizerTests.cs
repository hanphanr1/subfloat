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
    public void Fixed_seed_randomized_revisions_never_rewrite_committed_words_and_keep_tail_bounded()
    {
        var rng = new Random(133742);
        string[] vocab = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa"];
        var stabilizer = new StreamingDisplayStabilizer();

        for (int segment = 0; segment < 40; segment++)
        {
            stabilizer.Reset();
            var hypothesis = new List<string>();
            var lockedCommitted = new List<string>();

            for (int step = 0; step < 30; step++)
            {
                // Append 0..3 new words.
                int add = rng.Next(0, 4);
                for (int k = 0; k < add && hypothesis.Count < 45; k++)
                {
                    hypothesis.Add(vocab[rng.Next(vocab.Length)]);
                }

                // Randomly revise an earlier word (simulating beam search / hotword revision).
                if (hypothesis.Count > 0 && rng.NextDouble() < 0.35)
                {
                    int idx = rng.Next(hypothesis.Count);
                    hypothesis[idx] = vocab[rng.Next(vocab.Length)];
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
        }
    }
}
