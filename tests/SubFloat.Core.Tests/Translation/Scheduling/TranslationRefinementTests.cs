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
    public async Task Slow_local_calls_drop_refinement_without_using_the_live_slot()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, token) =>
            request.SourceText.EndsWith('.') ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Final(1, "When the GPU is full,");
        Assert.Equal(1, (await probe.Next()).Id);
        probe.Final(2, "the job slows down.");
        await probe.Started();
        await probe.Started();
        probe.Clock.Advance(2_000);
        hold.SetResult();
        Assert.Equal(2, (await probe.Next()).Id);
        Assert.True(SpinWait.SpinUntil(() => !probe.Scheduler.IsDispatching, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, probe.Scheduler.GetMetrics().DroppedRefinements);
        Assert.Equal(2, probe.Translator.CallCount);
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
}
