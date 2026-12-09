using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

public sealed class TranslationSchedulerMetricsTests
{
    [Fact]
    public async Task Completed_translations_are_counted_by_kind_whether_called_cached_or_covered()
    {
        await using var probe = new SchedulerProbe();
        probe.Partial(1, "one two three");
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three", false, null), await probe.Next());

        // The prefix already covers the final's words, so it publishes without a call.
        probe.Final(1, "one two three.");
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three", true, null), await probe.Next());

        probe.Final(2, "Second line.");
        Assert.Equal("[vi] Second line.", (await probe.Next()).Text);
        probe.Final(3, "Second line.");
        Assert.Equal("[vi] Second line.", (await probe.Next()).Text);

        TranslationSchedulerMetrics metrics = probe.Scheduler.GetMetrics();
        Assert.Equal(1, metrics.CompletedPrefixes);
        Assert.Equal(3, metrics.CompletedFinals);
        Assert.Equal(0, metrics.CompletedRefinements);
        Assert.Equal(4, metrics.CompletedTranslations);
        Assert.Equal(2, probe.Translator.CallCount);
    }

    [Fact]
    public void Metrics_add_every_counter()
    {
        var first = new TranslationSchedulerMetrics(1, 2, 3, 4, CompletedPrefixes: 5, CompletedFinals: 6);
        var second = new TranslationSchedulerMetrics(10, 20, 30, 40, CompletedPrefixes: 50, CompletedFinals: 60);

        Assert.Equal(new TranslationSchedulerMetrics(11, 22, 33, 44, 55, 66), first + second);
        Assert.Equal(15, first.CompletedTranslations);
    }
}
