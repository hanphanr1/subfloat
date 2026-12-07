using System.Collections.Immutable;
using System.Threading.Channels;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

/// <summary>
/// The scheduler feeding a real presenter with a local (non-streaming) translator: a provisional prefix translation
/// is replaced, never kept beside the translation that covers it.
/// </summary>
public sealed class TranslationSchedulerOverlayTests
{
    private const string Prefix = "Hello everyone welcome to the show";
    private const string LongerPrefix = Prefix + " today";
    private const string FirstFinal = Prefix + " today and tonight.";
    private const string SecondFinal = "Let us begin.";

    [Theory]
    [InlineData(CaptionMode.Dual)]
    [InlineData(CaptionMode.Translation)]
    public async Task Coalesced_finals_retract_the_local_provisional_translation_they_cover(CaptionMode mode)
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(
            concurrency: 1,
            coalesceFinals: true,
            gate: (request, token) => request.SourceText == LongerPrefix ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = CreatePresenter(mode, clock);
        var published = new List<(int Id, string Text, bool IsFinal)>();
        var applied = Channel.CreateUnbounded<TranslationUpdatedEvent>();
        probe.Scheduler.TranslationUpdated += update =>
        {
            lock (published)
            {
                published.Add((update.SegmentId, update.Text, update.IsFinal));
            }

            presenter.UpdateTranslation(new CaptionTranslationUpdate(update.SegmentId, update.Text, update.IsFinal));
            applied.Writer.TryWrite(update);
        };

        // Each update is read once the presenter has it.
        Task<TranslationUpdatedEvent> NextApplied() => SchedulerProbe.Within(applied.Reader.ReadAsync().AsTask());

        presenter.UpdatePartial(new CaptionPartialUpdate(1, Prefix, string.Empty, "en"));
        probe.Partial(1, Prefix);
        Assert.Equal(Prefix, (await probe.Started()).SourceText);
        TranslationUpdatedEvent shown = await NextApplied();
        Assert.Equal((1, "[vi] " + Prefix, false), (shown.SegmentId, shown.Text, shown.IsFinal));
        Assert.Contains("[vi] " + Prefix, Text(presenter.CurrentSnapshot.TranslationLines), StringComparison.Ordinal);

        // A longer prefix is being translated (the one local call) while both segments end.
        presenter.UpdatePartial(new CaptionPartialUpdate(1, LongerPrefix, string.Empty, "en"));
        probe.Partial(1, LongerPrefix);
        probe.Clock.Advance(1_600);
        Assert.Equal(LongerPrefix, (await probe.Started()).SourceText);
        presenter.ApplyFinal(new CaptionFinalUpdate(1, FirstFinal, TimeSpan.Zero, TimeSpan.FromSeconds(3), "en"));
        probe.Final(1, FirstFinal);
        presenter.ApplyFinal(new CaptionFinalUpdate(2, SecondFinal, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4), "en"));
        probe.Final(2, SecondFinal);

        hold.SetResult();
        TranslationUpdatedEvent final = await NextApplied();
        while (!final.IsFinal)
        {
            final = await NextApplied();
        }

        // One request for both finals, shown under the newest segment, after the provisional line was retracted.
        string combined = "[vi] " + FirstFinal + " " + SecondFinal;
        Assert.Equal((2, combined), (final.SegmentId, final.Text));
        Assert.Equal(FirstFinal + " " + SecondFinal, probe.Translator.Calls[^1].Request.SourceText);
        lock (published)
        {
            int retraction = published.FindIndex(static update => update is { Id: 1, Text.Length: 0, IsFinal: false });
            int replacement = published.FindIndex(update => update.IsFinal && update.Id == 2);
            Assert.InRange(retraction, 0, replacement - 1);
        }

        string translation = Text(presenter.CurrentSnapshot.TranslationLines);
        Assert.Equal(combined, translation);
        Assert.Equal(1, Occurrences(translation, "Hello everyone"));
    }

    [Fact]
    public async Task A_failed_local_final_retracts_its_provisional_translation_and_reports_the_failure()
    {
        await using var probe = new SchedulerProbe(concurrency: 1, coalesceFinals: true);
        probe.Translator.WhenSource(FirstFinal, TranslationResult.Unavailable("offline"));
        var clock = new ManualTimeProvider();
        using CaptionPresenter presenter = CreatePresenter(CaptionMode.Dual, clock);
        probe.Scheduler.TranslationUpdated += update =>
            presenter.UpdateTranslation(new CaptionTranslationUpdate(update.SegmentId, update.Text, update.IsFinal));

        presenter.UpdatePartial(new CaptionPartialUpdate(1, Prefix, string.Empty, "en"));
        probe.Partial(1, Prefix);
        Assert.Equal("[vi] " + Prefix, (await probe.Next()).Text);

        presenter.ApplyFinal(new CaptionFinalUpdate(1, FirstFinal, TimeSpan.Zero, TimeSpan.FromSeconds(3), "en"));
        probe.Final(1, FirstFinal);

        // The provisional prefix does not stand in for a sentence that could not be translated.
        Assert.Equal((1, string.Empty, false), Shape(await probe.Next()));
        SchedulerProbe.Notice failure = await probe.Next();
        Assert.Equal((1, (string?)null, true), Shape(failure));
        Assert.Equal(TranslationUnavailableReason.ProviderError, failure.Reason);
        Assert.Equal(string.Empty, Text(presenter.CurrentSnapshot.TranslationLines));
    }

    private static (int, string?, bool) Shape(SchedulerProbe.Notice notice) => (notice.Id, notice.Text, notice.IsFinal);

    private static CaptionPresenter CreatePresenter(CaptionMode mode, ManualTimeProvider clock)
    {
        var presenter = new CaptionPresenter(
            new CaptionPresenterOptions { Mode = mode, CellsPerLine = 120, TargetLanguage = "vi" }, clock);
        presenter.SetStatus(CaptionOverlayStatus.Listening);
        return presenter;
    }

    private static string Text(ImmutableArray<CaptionLine> lines) =>
        string.Join(" ", lines.Where(static line => !line.IsEmpty && !line.IsSourceFallback).Select(static line => line.Text));

    private static int Occurrences(string text, string value)
    {
        int count = 0;
        for (int index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
