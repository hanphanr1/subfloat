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
    // - Source-mode presenter: changing 1 line allocates at most ~1 string + 1 two-element array + 1 immutable snapshot (< 400 B/update).
    // - Dual-mode presenter: changing 1 line allocates < 512 B/update.
    // - Duplicate/no-op update: 0 B/update.
    private const long SourceModeBudgetBytes = MeasuredIterations * 400L;
    private const long DualModeBudgetBytes = MeasuredIterations * 512L;

    private static readonly string[] CyclingTails =
    [
        "streaming",
        "captions",
        "smoothly",
        "today",
    ];

    [Fact]
    public void Source_mode_presenter_10k_live_updates_stay_within_allocation_budget()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Source, CellsPerLine = 42, TargetLanguage = "vi" },
            clock);
        const string committed = "Live bilingual captions stay steady on screen while";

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
            allocated <= SourceModeBudgetBytes,
            $"Source-mode presenter allocated {allocated:N0} bytes over {MeasuredIterations:N0} updates (budget {SourceModeBudgetBytes:N0} bytes).");
    }

    private static readonly string[] CyclingTranslations =
    [
        "Phụ đề song ngữ trực tiếp ổn định đang chạy",
        "Phụ đề song ngữ trực tiếp ổn định hiển thị",
        "Phụ đề song ngữ trực tiếp ổn định mượt mà",
        "Phụ đề song ngữ trực tiếp ổn định hôm nay",
    ];

    [Fact]
    public void Presenter_10k_live_updates_stay_within_allocation_budget()
    {
        var clock = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 42, TargetLanguage = "vi" },
            clock);

        const string committed = "Live bilingual captions stay steady on screen while";
        presenter.UpdatePartial(new CaptionPartialUpdate(1, committed, CyclingTails[0], "en"));
        Assert.Equal(
            CaptionTranslationDisposition.Displayed,
            presenter.UpdateTranslation(new CaptionTranslationUpdate(1, CyclingTranslations[0], IsFinal: false)).Disposition);

        for (int i = 0; i < WarmupIterations; i++)
        {
            presenter.UpdatePartial(new CaptionPartialUpdate(1, committed, CyclingTails[i & 3], "en"));
            presenter.UpdateTranslation(new CaptionTranslationUpdate(1, CyclingTranslations[i & 3], IsFinal: false));
        }

        int translationDisplayed = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredIterations; i++)
        {
            if ((i & 1) == 0)
            {
                presenter.UpdatePartial(new CaptionPartialUpdate(1, committed, CyclingTails[(i >> 1) & 3], "en"));
            }
            else
            {
                CaptionTranslationResult tr = presenter.UpdateTranslation(
                    new CaptionTranslationUpdate(1, CyclingTranslations[(i >> 1) & 3], IsFinal: false));
                if (tr.Disposition == CaptionTranslationDisposition.Displayed)
                {
                    translationDisplayed++;
                }
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(MeasuredIterations / 2, translationDisplayed);
        Assert.True(
            allocated <= DualModeBudgetBytes,
            $"Dual-mode presenter allocated {allocated:N0} bytes over {MeasuredIterations:N0} updates (budget {DualModeBudgetBytes:N0} bytes).");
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
