using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class PrefixCommitTrackerTests
{
    [Fact]
    public void Commits_every_six_new_stable_words()
    {
        var tracker = new PrefixCommitTracker();

        Assert.Null(Evaluate(tracker, "one two three four five", interval: false));
        Assert.Equal("one two three four five six", Evaluate(tracker, "one two three four five six", interval: false));
        Assert.Null(Evaluate(tracker, "one two three four five six seven", interval: false));
        Assert.Equal("one two three four five six seven eight nine ten eleven twelve",
            Evaluate(tracker, "one two three four five six seven eight nine ten eleven twelve", interval: false));
    }

    [Fact]
    public void Commits_two_new_words_once_the_interval_passed()
    {
        var tracker = new PrefixCommitTracker();

        Assert.Null(Evaluate(tracker, "hello", interval: true));
        Assert.Equal("hello there", Evaluate(tracker, "hello there", interval: true));
        Assert.Null(Evaluate(tracker, "hello there friend", interval: true));
    }

    [Fact]
    public void Commits_at_clause_punctuation()
    {
        var tracker = new PrefixCommitTracker();

        Assert.Equal("First, we spin up the database,", Evaluate(tracker, "First, we spin up the database, then", interval: false));
    }

    [Fact]
    public void A_reset_starts_the_next_utterance_from_nothing()
    {
        var tracker = new PrefixCommitTracker();
        Evaluate(tracker, "one two three four five six", interval: false);

        tracker.Reset();

        Assert.Equal(string.Empty, tracker.LastPrefix);
        Assert.Equal("seven eight", Evaluate(tracker, "seven eight", interval: true));
    }

    [Fact]
    public void Evaluating_without_a_commit_allocates_nothing()
    {
        var tracker = new PrefixCommitTracker();
        string text = "one two three four five six seven ";
        string committed = text[..^1];
        Evaluate(tracker, "one two three four five six", interval: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            tracker.Evaluate(text.AsSpan(), committed, "en", intervalElapsed: false);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static string? Evaluate(PrefixCommitTracker tracker, string committed, bool interval) =>
        tracker.Evaluate(committed + " ", committed, "en", interval);
}
