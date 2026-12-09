using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

public sealed class TranslationRefinementTests
{
    [Fact]
    public async Task Completed_multi_chunk_sentence_is_translated_again_after_the_anchor_final()
    {
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, concurrency: 3);
        probe.Final(1, "When the GPU is full,");
        Assert.Equal(1, (await probe.Next()).Id);
        probe.Final(2, "the job slows down.");
        Assert.Equal("[vi] the job slows down.", (await probe.Next()).Text);
        Assert.Equal("[vi] When the GPU is full, the job slows down.", (await probe.Next()).Text);
        Assert.Equal(1, probe.Scheduler.GetMetrics().CompletedRefinements);
    }

    [Fact]
    public async Task Long_multi_chunk_sentence_from_twenty_four_second_rollover_still_refines_within_600_char_cap()
    {
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, concurrency: 3);
        string firstChunk = string.Join(' ', Enumerable.Repeat("when the GPU is full the job slows down", 8));
        Assert.InRange(firstChunk.Length, 310, 450);

        probe.Final(1, firstChunk);
        Assert.Equal(1, (await probe.Next()).Id);
        probe.Final(2, "so we flush the queue.");
        Assert.Equal("[vi] so we flush the queue.", (await probe.Next()).Text);
        Assert.Equal($"[vi] {firstChunk} so we flush the queue.", (await probe.Next()).Text);
        Assert.Equal(1, probe.Scheduler.GetMetrics().CompletedRefinements);
    }

    [Fact]
    public async Task Local_refinement_skips_sentences_over_300_chars_so_local_slot_never_stalls()
    {
        await using var probe = new SchedulerProbe(TranslatorKind.Local, concurrency: 1);
        string firstChunk = string.Join(' ', Enumerable.Repeat("when the GPU is full the job slows down", 8));
        Assert.InRange(firstChunk.Length, 310, 450);

        probe.Final(1, firstChunk);
        Assert.Equal(1, (await probe.Next()).Id);
        probe.Final(2, "so we flush the queue.");
        Assert.Equal("[vi] so we flush the queue.", (await probe.Next()).Text);
        Assert.True(SpinWait.SpinUntil(() => !probe.Scheduler.IsDispatching, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, probe.Scheduler.GetMetrics().CompletedRefinements);
        Assert.Equal(1, probe.Scheduler.GetMetrics().DroppedRefinements);
        Assert.Equal(2, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Refinement_context_holds_only_lines_before_the_sentence_start()
    {
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, concurrency: 3);
        probe.Final(1, "The demo starts now.");
        Assert.Equal(1, (await probe.Next()).Id);
        probe.Final(2, "When the GPU is full,");
        Assert.Equal(2, (await probe.Next()).Id);
        probe.Final(3, "the job slows down.");
        Assert.Equal("[vi] the job slows down.", (await probe.Next()).Text);
        Assert.Equal("[vi] When the GPU is full, the job slows down.", (await probe.Next()).Text);

        TranslationRequest refinement = Assert.Single(probe.Translator.Calls, static call => call.Request.IsRefinement).Request;
        Assert.Equal("When the GPU is full, the job slows down.", refinement.SourceText);
        Assert.Equal(new[] { "The demo starts now." }, refinement.ContextFinals);
        TranslationContextPair pair = Assert.Single(refinement.ContextPairs);
        Assert.Equal(new TranslationContextPair("The demo starts now.", "[vi] The demo starts now."), pair);
    }

    [Fact]
    public async Task Context_pairs_stay_chronological_after_an_out_of_order_completion()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, concurrency: 3,
            gate: (request, token) => request.SourceText == "First line." ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Final(1, "First line.");
        Assert.Equal("First line.", (await probe.Started()).SourceText);
        probe.Final(2, "Second line.");
        Assert.Equal((2, "[vi] Second line."), Shape(await probe.Next()));
        hold.SetResult();
        Assert.Equal((1, "[vi] First line."), Shape(await probe.Next()));

        probe.Final(3, "Third line.");
        Assert.Equal((3, "[vi] Third line."), Shape(await probe.Next()));
        TranslationRequest third = probe.Translator.Calls.Single(static call => call.Request.SourceText == "Third line.").Request;
        Assert.Equal(new[] { "First line.", "Second line." }, third.ContextPairs.Select(static pair => pair.Source));
    }

    [Fact]
    public async Task Slow_local_calls_drop_refinement_without_using_the_live_slot()
    {
        // Smoothed call time 0.3 * 1400 + 0.7 * 1500 = 1470 ms is over the local budget while the sentence is still fresh.
        await using var probe = await TwoTimedLocalFinals(firstMs: 1_500, secondMs: 1_400);
        Assert.True(SpinWait.SpinUntil(() => !probe.Scheduler.IsDispatching, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, probe.Scheduler.GetMetrics().DroppedRefinements);
        Assert.Equal(0, probe.Scheduler.GetMetrics().CompletedRefinements);
        Assert.Equal(2, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Local_refinement_still_runs_when_calls_take_about_a_cpu_second()
    {
        await using var probe = await TwoTimedLocalFinals(firstMs: 1_000, secondMs: 1_000);
        Assert.Equal("[vi] When the GPU is full, the job slows down.", (await probe.Next()).Text);
        Assert.Equal(1, probe.Scheduler.GetMetrics().CompletedRefinements);
        Assert.Equal(0, probe.Scheduler.GetMetrics().DroppedRefinements);
        Assert.Equal(3, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Local_provisional_never_shrinks_below_half_of_the_visible_preview_for_the_same_segment()
    {
        await using var probe = new SchedulerProbe();
        probe.Translator
            .WhenSource("Okay so today we test", "Được rồi, hôm nay chúng ta sẽ thử nghiệm")
            .WhenSource("Okay so today we test the", "Được")
            .WhenSource("Okay so today we test the model", "Được rồi, hôm nay chúng ta sẽ thử nghiệm mô hình");

        probe.Partial(1, "Okay so today we test");
        Assert.Equal("Được rồi, hôm nay chúng ta sẽ thử nghiệm", (await probe.Next()).Text);
        await probe.Started();
        probe.Partial(1, "Okay so today we test the");
        Assert.Equal("Okay so today we test the", (await probe.Started()).SourceText.TrimEnd());
        Assert.True(SpinWait.SpinUntil(() => !probe.Scheduler.IsDispatching && probe.Translator.CallCount == 2, TimeSpan.FromSeconds(5)));
        Assert.False(probe.HasNotice);
        Assert.Equal(1, probe.Scheduler.GetMetrics().CompletedPrefixes);

        probe.Partial(1, "Okay so today we test the model");
        Assert.Equal("Được rồi, hôm nay chúng ta sẽ thử nghiệm mô hình", (await probe.Next()).Text);
        Assert.Equal(2, probe.Scheduler.GetMetrics().CompletedPrefixes);
    }

    private static async Task<SchedulerProbe> TwoTimedLocalFinals(int firstMs, int secondMs)
    {
        var first = SchedulerProbe.Gate();
        var second = SchedulerProbe.Gate();
        var probe = new SchedulerProbe(gate: (request, token) => request.SourceText switch
        {
            "When the GPU is full," => first.Task.WaitAsync(token),
            "the job slows down." => second.Task.WaitAsync(token),
            _ => Task.CompletedTask,
        });
        probe.Final(1, "When the GPU is full,");
        await probe.Started();
        probe.Clock.Advance(firstMs);
        first.SetResult();
        Assert.Equal(1, (await probe.Next()).Id);
        probe.Final(2, "the job slows down.");
        await probe.Started();
        probe.Clock.Advance(secondMs);
        second.SetResult();
        Assert.Equal("[vi] the job slows down.", (await probe.Next()).Text);
        return probe;
    }

    [Fact]
    public void Refinement_replaces_visible_sentence_once_and_preserves_line_id()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(new CaptionPresenterOptions
        {
            Mode = CaptionMode.Dual,
            TargetLanguage = "vi",
            CellsPerLine = 80,
        }, clock);
        presenter.ApplyFinal(new CaptionFinalUpdate(1, "When the GPU is full,", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "GPU hết chỗ,", IsFinal: true));
        presenter.ApplyFinal(new CaptionFinalUpdate(2, "the job slows down.", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "tác vụ bị chậm.", IsFinal: true));
        CaptionLine original = Assert.Single(presenter.CurrentSnapshot.TranslationLines, static line => !line.IsEmpty);

        var oversized = presenter.UpdateTranslation(new CaptionTranslationUpdate(2, new string('a', 90),
            IsFinal: true, IsRefinement: true, RefinementStartSegmentId: 1));
        Assert.Equal(CaptionTranslationDisposition.HistoryOnly, oversized.Disposition);
        Assert.Equal(original, oversized.Snapshot.TranslationLines[0]);

        const string refined = "Tác vụ chậm lại khi GPU hết bộ nhớ.";
        var replacement = presenter.UpdateTranslation(new CaptionTranslationUpdate(2, refined,
            IsFinal: true, IsRefinement: true, RefinementStartSegmentId: 1));
        Assert.Equal(CaptionTranslationDisposition.Displayed, replacement.Disposition);
        CaptionLine visible = Assert.Single(replacement.Snapshot.TranslationLines, static line => !line.IsEmpty);
        Assert.Equal(original.LineId, visible.LineId);
        Assert.Equal(refined, visible.Text);
        Assert.Equal(0, replacement.Snapshot.TranslationScrollDelta);
        Assert.Equal(CaptionTrackTransition.Updated, replacement.Snapshot.TranslationTransition);
        Assert.Equal(CaptionTranslationDisposition.HistoryOnly,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(2, "Bản dịch khác.", IsFinal: true, IsRefinement: true)).Disposition);
    }

    private static (int, string?) Shape(SchedulerProbe.Notice notice) => (notice.Id, notice.Text);
}
