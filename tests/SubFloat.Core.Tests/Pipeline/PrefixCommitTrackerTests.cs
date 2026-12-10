using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class PrefixCommitTrackerTests
{
    [Fact]
    public void Commits_every_eight_new_stable_words()
    {
        var tracker = new PrefixCommitTracker();

        Assert.Null(Evaluate(tracker, "one two three four five six seven", interval: false));
        Assert.Equal("one two three four five six seven eight",
            Evaluate(tracker, "one two three four five six seven eight", interval: false));
        Assert.Null(Evaluate(tracker, "one two three four five six seven eight nine", interval: false));
        Assert.Equal("one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen",
            Evaluate(tracker, "one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen", interval: false));
    }

    [Fact]
    public void Commits_three_new_words_once_the_interval_passed_and_never_isolated_two_words()
    {
        var tracker = new PrefixCommitTracker();

        Assert.Null(Evaluate(tracker, "hello", interval: true));
        Assert.Null(Evaluate(tracker, "hello there", interval: true));
        Assert.Equal("hello there friend", Evaluate(tracker, "hello there friend", interval: true));
        Assert.Null(Evaluate(tracker, "hello there friend today", interval: true));
        Assert.Null(Evaluate(tracker, "hello there friend today again", interval: true));
        Assert.Equal("hello there friend today again soon", Evaluate(tracker, "hello there friend today again soon", interval: true));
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
        Evaluate(tracker, "one two three four five six seven eight", interval: false);

        tracker.Reset();

        Assert.Equal(string.Empty, tracker.LastPrefix);
        Assert.Null(Evaluate(tracker, "seven eight", interval: true));
        Assert.Equal("seven eight nine", Evaluate(tracker, "seven eight nine", interval: true));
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
