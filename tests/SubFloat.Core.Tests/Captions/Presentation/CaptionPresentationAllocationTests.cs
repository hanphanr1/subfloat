using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Presentation;

public sealed class CaptionPresentationAllocationTests
{
    private const int WarmupIterations = 200;
    private const int MeasuredIterations = 10_000;

    // Conservative per-update allocation budgets across 10,000 live updates after warm-up:
    // - Layouter: changing 1 line allocates at most ~1 string + 1 two-element ImmutableArray backing array (< 400 B/update).
    // - Presenter: changing 1 line allocates layouter output + 1 immutable snapshot (< 512 B/update).
    // - Duplicate/no-op update: 0 B/update.
    private const long LayouterBudgetBytes = MeasuredIterations * 400L;
    private const long PresenterBudgetBytes = MeasuredIterations * 512L;

    private static readonly string[] CyclingTails =
    [
        "streaming",
        "captions",
        "smoothly",
        "today",
    ];

    [Fact]
    public void Layouter_10k_live_updates_stay_within_allocation_budget()
    {
        using var layouter = new CaptionLineLayouter(cellsPerLine: 42);
        const string committed = "Live bilingual captions stay steady on screen while";

        for (int i = 0; i < WarmupIterations; i++)
        {
            layouter.ApplyPartial(1, committed, CyclingTails[i & 3], "en");
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredIterations; i++)
        {
            layouter.ApplyPartial(1, committed, CyclingTails[i & 3], "en");
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(
            allocated <= LayouterBudgetBytes,
            $"Layouter allocated {allocated:N0} bytes over {MeasuredIterations:N0} updates (budget {LayouterBudgetBytes:N0} bytes).");
    }

    [Fact]
    public void Presenter_10k_live_updates_stay_within_allocation_budget()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 42, TargetLanguage = "vi" },
            clock);

        const string committed = "Live bilingual captions stay steady on screen while";
        presenter.UpdatePartial(new CaptionPartialUpdate(1, committed, CyclingTails[0], "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Phụ đề song ngữ trực tiếp ổn định trên màn hình", IsFinal: true));

        for (int i = 0; i < WarmupIterations; i++)
        {
            presenter.UpdatePartial(new CaptionPartialUpdate(1, committed, CyclingTails[i & 3], "en"));
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredIterations; i++)
        {
            presenter.UpdatePartial(new CaptionPartialUpdate(1, committed, CyclingTails[i & 3], "en"));
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(
            allocated <= PresenterBudgetBytes,
            $"Presenter allocated {allocated:N0} bytes over {MeasuredIterations:N0} updates (budget {PresenterBudgetBytes:N0} bytes).");
    }

    [Fact]
    public void Duplicate_presenter_updates_allocate_zero_bytes()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 42, TargetLanguage = "vi" },
            clock);

        var update = new CaptionPartialUpdate(1, "Hello world", "today", "en");
        presenter.UpdatePartial(update);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            presenter.UpdatePartial(update);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }
}
