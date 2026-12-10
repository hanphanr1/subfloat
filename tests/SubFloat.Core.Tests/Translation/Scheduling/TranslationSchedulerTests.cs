using System.Globalization;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

public sealed class TranslationSchedulerTests
{
    [Fact]
    public async Task Isolated_one_or_two_word_partials_are_never_translated_or_displayed()
    {
        await using var probe = new SchedulerProbe();

        probe.Partial(1, "you");
        probe.Partial(1, "you can");
        probe.Partial(1, "and also");
        probe.Partial(1, "your pronoun");
        Assert.True(SpinWait.SpinUntil(() => !probe.Scheduler.IsDispatching, TimeSpan.FromSeconds(5)));

        Assert.Equal(0, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);

        // Once a full clean clause arrives, translation proceeds normally.
        probe.Partial(1, "you can practice your listening skills");
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] you can practice your listening skills", false, null), await probe.Next());
        Assert.Equal(1, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Single_chunk_local_final_does_not_schedule_redundant_refinement_call()
    {
        await using var probe = new SchedulerProbe();

        probe.Partial(1, "you can practice your listening skills");
        Assert.Equal("[vi] you can practice your listening skills", (await probe.Next()).Text);

        probe.Partial(1, "you can practice your listening skills and also your pronunciation skills");
        Assert.Equal("[vi] you can practice your listening skills and also your pronunciation skills", (await probe.Next()).Text);

        probe.Final(1, "you can practice your listening skills and also your pronunciation skills.");
        Assert.Equal("[vi] you can practice your listening skills and also your pronunciation skills", (await probe.Next()).Text);
        Assert.True(SpinWait.SpinUntil(() => !probe.Scheduler.IsDispatching, TimeSpan.FromSeconds(5)));

        Assert.Equal(0, probe.Scheduler.GetMetrics().CompletedRefinements);
        Assert.Equal(2, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Sequential_finals_keep_context_in_input_order()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, token) =>
            request.SourceText == "first" ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Final(10, "first");
        await probe.Started();
        hold.SetResult();
        Assert.Equal(10, (await probe.Next()).Id);
        probe.Final(20, "second");
        Assert.Equal(20, (await probe.Next()).Id);
        probe.Final(30, "third");
        Assert.Equal(30, (await probe.Next()).Id);
        probe.Final(40, "fourth");
        Assert.Equal(40, (await probe.Next()).Id);

        Assert.Equal(new[] { "first" }, probe.Translator.Calls[1].Request.ContextFinals);
        Assert.Equal(new[] { "first", "second" }, probe.Translator.Calls[2].Request.ContextFinals);
        Assert.Equal(new[] { "second", "third" }, probe.Translator.Calls[3].Request.ContextFinals);
    }

    [Theory]
    [InlineData(800, 166, true)]
    [InlineData(801, 166, false)]
    [InlineData(800, 167, false)]
    public async Task Pending_final_merges_only_within_freshness_and_length_bounds(
        int ageMs, int nextLength, bool merges)
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, token) =>
            request.SourceText == "first." ? hold.Task.WaitAsync(token) : Task.CompletedTask, coalesceFinals: true);
        const string pending = "older pending";
        string newest = new('x', nextLength);
        probe.Final(10, "first.");
        await probe.Started();
        probe.Final(20, pending);
        probe.Clock.Advance(ageMs);
        probe.Final(30, newest);
        hold.SetResult();

        Assert.Equal(10, (await probe.Next()).Id);
        Assert.Equal(30, (await probe.Next()).Id);
        Assert.Equal(2, probe.Translator.CallCount);
        Assert.Equal(merges ? pending + " " + newest : newest, probe.Translator.Calls[1].Request.SourceText);
        Assert.Equal(merges ? 1 : 0, probe.Scheduler.GetMetrics().MergedStaleChunks);
        Assert.Equal(merges ? 0 : 1, probe.Scheduler.GetMetrics().DroppedStaleChunks);
    }

    [Fact]
    public async Task Remote_finals_publish_in_completion_order_and_keep_older_ids_for_history()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
            request.SourceText == "older" ? hold.Task.WaitAsync(token) : Task.CompletedTask);

        probe.Final(1, "older");
        await probe.Started();
        probe.Final(2, "newer");
        Assert.Equal(2, (await probe.Next()).Id);
        hold.SetResult();
        Assert.Equal(1, (await probe.Next()).Id);
    }

    [Fact]
    public async Task Remote_partial_starts_and_displays_while_the_previous_final_is_in_flight()
    {
        var releaseFinal = SchedulerProbe.Gate();
        var lateFinal = new TaskCompletionSource<TranslationUpdatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
            request.IsPartial ? Task.CompletedTask : releaseFinal.Task.WaitAsync(token));
        probe.Scheduler.TranslationUpdated += update =>
        {
            if (update.IsFinal)
            {
                lateFinal.TrySetResult(update);
            }
        };

        probe.Final(1, "first final");
        Assert.False((await probe.Started()).IsPartial);
        probe.Partial(2, "one two three");
        Assert.True((await probe.Started()).IsPartial);
        Assert.Equal(2, (await probe.Next()).Id);
        releaseFinal.SetResult();
        Assert.True((await SchedulerProbe.Within(lateFinal.Task)).HistoryOnly);
        Assert.Equal(1, (await probe.Next()).Id);
    }

    [Fact]
    public async Task Remote_cached_prefix_displays_while_the_earlier_final_is_in_flight()
    {
        var releaseSecondFinal = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
            request.SourceText == "held final" ? releaseSecondFinal.Task.WaitAsync(token) : Task.CompletedTask);

        probe.Final(1, "cached three words");
        Assert.Equal("cached three words", (await probe.Started()).SourceText);
        Assert.Equal(1, (await probe.Next()).Id);

        probe.Final(2, "held final");
        Assert.Equal("held final", (await probe.Started()).SourceText);
        probe.Partial(3, "cached three words");
        var cachedPrefix = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(3, "[vi] cached three words", false, null), cachedPrefix);
        releaseSecondFinal.SetResult();

        var secondFinal = await probe.Next();
        Assert.Equal(2, secondFinal.Id);
        Assert.True(secondFinal.IsFinal);
        Assert.Equal(2, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Prefixes_start_at_once_and_local_calls_are_paced_by_the_measured_call_time()
    {
        var first = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, _) =>
            request.SourceText == "one two three" ? first.Task : Task.CompletedTask);

        // No debounce on eligible prefixes: a committed prefix starts at once.
        probe.Partial(1, "one two three");
        Assert.Equal("one two three", (await probe.Started()).SourceText);

        // The call already spent the measured interval, so the next local prefix can start immediately.
        probe.Partial(1, "one two three four five");
        probe.Clock.Advance(1_600);
        first.SetResult();
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three", false, null), await probe.Next());
        Assert.Equal("one two three four five", (await probe.Started()).SourceText);
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three four five", false, null), await probe.Next());
        Assert.DoesNotContain(probe.Translator.Calls, static call => call.WasCancelled);
    }

    [Fact]
    public async Task Fast_local_prefixes_have_no_minimum_wait()
    {
        await using var probe = new SchedulerProbe();
        probe.Partial(1, "one two three");
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three", false, null), await probe.Next());
        Assert.Equal(TranslationScheduler.MinimumLocalPrefixInterval, probe.Scheduler.LocalPrefixInterval);

        probe.Partial(1, "one two three four");
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three four", false, null), await probe.Next());
    }

    [Fact]
    public async Task Local_same_segment_partials_never_cancel_in_flight_prefix_while_final_preempts_stale_prefix()
    {
        var first = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, token) =>
            request.SourceText == "one two three" ? first.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Partial(1, "one two three");
        Assert.Equal("one two three", (await probe.Started()).SourceText);

        // Newer same-segment partials coalesce without cancelling the running local decode.
        probe.Partial(1, "one two three four");
        probe.Partial(1, "one two three four five six");
        Assert.DoesNotContain(probe.Translator.Calls, static call => call.WasCancelled);

        // Once the final arrives with significantly more words, the superseded local greedy prefix is preempted
        // immediately so the final does not queue behind stale work, and pending prefixes of segment 1 are dropped.
        probe.Final(1, "one two three four five six seven.");

        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three four five six seven.", true, null), await probe.Next());
        await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());
        Assert.True(Assert.Single(probe.Translator.Calls, static call => call.Request.SourceText == "one two three").WasCancelled);
        Assert.Equal(2, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task Local_final_matching_in_flight_prefix_words_lets_it_finish_and_reuses_it_without_cancelling()
    {
        var first = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, token) =>
            request.SourceText == "the cat sat on the mat" ? first.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Partial(1, "the cat sat on the mat");
        Assert.Equal("the cat sat on the mat", (await probe.Started()).SourceText);

        probe.Final(1, "the cat sat on the mat.");
        first.SetResult();

        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] the cat sat on the mat", false, null), await probe.Next());
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] the cat sat on the mat", true, null), await probe.Next());
        Assert.DoesNotContain(probe.Translator.Calls, static call => call.WasCancelled);
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);
    }

    [Theory]
    [InlineData("and also your")]
    [InlineData("and also your,")]
    [InlineData("although your,")]
    [InlineData("to the of")]
    [InlineData("to the of.")]
    [InlineData("also got")]
    [InlineData("pronoun")]
    public async Task OnPartial_blocks_short_and_pure_function_word_fragments_with_zero_translator_calls(string fragment)
    {
        await using var probe = new SchedulerProbe();
        probe.Partial(1, fragment);
        // Rejected synchronously before queuing or waking the dispatcher.
        Assert.False(probe.Scheduler.IsDispatching);

        // Submit a valid control on a distinct segment so it cannot coalesce with segment 1, proving fragment never queued or ran.
        probe.Partial(2, "Check your microphone level");
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] Check your microphone level", false, null), await probe.Next());
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.Equal("Check your microphone level", Assert.Single(probe.Translator.Calls).Request.SourceText);
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task OnPartial_allows_meaningful_punctuated_compound_clause()
    {
        await using var probe = new SchedulerProbe();
        probe.Partial(1, "Kubernetes deployment,");
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] Kubernetes deployment,", false, null), await probe.Next());
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.Equal("Kubernetes deployment,", Assert.Single(probe.Translator.Calls).Request.SourceText);
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task A_final_covered_by_the_last_translated_prefix_costs_no_call()
    {
        await using var probe = new SchedulerProbe();
        probe.Partial(1, "the cat sat on the mat");
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] the cat sat on the mat", false, null), await probe.Next());

        probe.Final(1, "the cat sat on the mat.");
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] the cat sat on the mat", true, null), await probe.Next());
        Assert.Equal(1, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Remote_prefix_without_output_is_replaced_while_young()
    {
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
            request.SourceText == "young prefix words" ? Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token) : Task.CompletedTask);
        probe.Partial(1, "young prefix words");
        Assert.Equal("young prefix words", (await probe.Started()).SourceText);

        probe.Clock.Advance(399);
        probe.Partial(2, "newer prefix words");
        Assert.Equal("newer prefix words", (await probe.Started()).SourceText);
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] newer prefix words", false, null), await probe.Next());
        await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());
        Assert.True(Assert.Single(probe.Translator.Calls, call => call.Request.SourceText == "young prefix words").WasCancelled);
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task Remote_prefix_older_than_the_cancel_window_finishes_and_the_newer_one_waits()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
            request.SourceText == "old prefix words" ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Partial(1, "old prefix words");
        Assert.Equal("old prefix words", (await probe.Started()).SourceText);

        probe.Clock.Advance((int)TranslationScheduler.RemoteCancelWindow.TotalMilliseconds);
        probe.Partial(1, "newer prefix words");
        Assert.Equal(1, probe.Translator.CallCount);
        hold.SetResult();

        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] old prefix words", false, null), await probe.Next());
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] newer prefix words", false, null), await probe.Next());
        Assert.DoesNotContain(probe.Translator.Calls, static call => call.WasCancelled);
    }

    [Fact]
    public async Task Slow_local_provider_keeps_translating_prefixes_paced_by_its_live_call_time()
    {
        var slow = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(partials: false, gate: (request, token) =>
            request.SourceText == "slow final" ? slow.Task.WaitAsync(token) : Task.CompletedTask);

        // A 2 s final: the provider advertises it cannot afford partials, which no longer switches prefixes off.
        probe.Final(1, "slow final");
        await probe.Started();
        probe.Clock.Advance(2_000);
        slow.SetResult();
        await probe.Next();

        probe.Partial(2, "one two three");
        var request = await probe.Started();
        Assert.True(request.IsPartial);
        Assert.Equal(new[] { "slow final" }, request.ContextFinals);
        Assert.False((await probe.Next()).IsFinal);

        // The moving call time (0.3 x 0 + 0.7 x 2 s = 1.4 s) sets the next interval: 1.4 s.
        Assert.Equal(TimeSpan.FromMilliseconds(1_400), probe.Scheduler.LocalPrefixInterval);
        probe.Partial(2, "one two three four");
        await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(1_400)));
        probe.Clock.Advance(1_399);
        Assert.Equal(2, probe.Translator.CallCount);
        probe.Clock.Advance(1);
        Assert.Equal("one two three four", (await probe.Started()).SourceText);
    }

    [Fact]
    public async Task Cache_reuses_normalised_results_and_coalesces_concurrent_duplicates()
    {
        var hold = SchedulerProbe.Gate();
        var glossary = Glossary.Create(new[] { new GlossaryTerm("words", "từ") });
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
            request.SourceText == "same words" ? hold.Task.WaitAsync(token) : Task.CompletedTask, glossary: glossary);

        probe.Final(1, "same words");
        Assert.Same(glossary, (await probe.Started()).Glossary);
        probe.Final(2, " same  words ", "EN");
        hold.SetResult();

        var first = await probe.Next();
        var duplicate = await probe.Next();
        Assert.Equal(1, first.Id);
        Assert.Equal(2, duplicate.Id);
        Assert.Equal(first.Text, duplicate.Text);
        probe.Final(4, "same words");
        Assert.Equal(first.Text, (await probe.Next()).Text);
        Assert.Equal(1, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Remote_final_can_start_on_a_free_slot_while_its_cancelled_partial_unwinds()
    {
        var releasePartial = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, _) =>
            request.IsPartial ? releasePartial.Task : Task.CompletedTask);
        try
        {
            probe.Partial(1, "one two three");
            probe.Clock.Advance(700);
            Assert.True((await probe.Started()).IsPartial);

            probe.Final(1, "one two three");
            Assert.False((await probe.Started()).IsPartial);
            Assert.True((await probe.Next()).IsFinal);
        }
        finally
        {
            releasePartial.SetResult();
        }

        await SchedulerProbe.Within(probe.Scheduler.StopAsync());
        await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());
        Assert.Contains(probe.Translator.Calls, call => call.Request.IsPartial && call.WasCancelled);
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task Remote_final_replaces_queued_work_and_waits_for_an_identical_inflight_result()
    {
        var releaseDuplicate = SchedulerProbe.Gate();
        var releaseOther = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) => request.SourceText switch
        {
            "slow duplicate" => releaseDuplicate.Task.WaitAsync(token),
            "other active final" => releaseOther.Task.WaitAsync(token),
            _ => Task.CompletedTask,
        });
        probe.Final(1, "slow duplicate");
        Assert.Equal("slow duplicate", (await probe.Started()).SourceText);
        probe.Final(2, "other active final");
        Assert.Equal("other active final", (await probe.Started()).SourceText);
        probe.Final(3, "independent final");
        probe.Final(4, "slow duplicate");
        probe.Final(5, "slow duplicate");
        releaseOther.SetResult();

        Assert.Equal(2, (await probe.Next()).Id);
        releaseDuplicate.SetResult();

        Assert.Equal(1, (await probe.Next()).Id);
        Assert.Equal(5, (await probe.Next()).Id);
        Assert.Equal(2, probe.Translator.CallCount);
        Assert.Equal(2, probe.Scheduler.GetMetrics().DroppedStaleChunks);
    }

    [Fact]
    public async Task Provider_exception_publishes_source_only_and_retries_only_on_a_later_final_after_backoff()
    {
        await using var probe = new SchedulerProbe();
        probe.Translator.EnqueueException(new InvalidOperationException("untrusted provider details"));
        probe.Final(1, "failure");

        var failure = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(1, null, true, TranslationUnavailableReason.ProviderError), failure);
        probe.Partial(2, "one two three");
        probe.Clock.Advance(4_000);
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.Equal(0, probe.Clock.ActiveTimers);

        probe.Translator.EnqueueResult(TranslationResult.Unavailable("untrusted provider details"));
        probe.Final(2, "fails again");
        var secondFailure = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(2, null, true, TranslationUnavailableReason.ProviderError), secondFailure);
        probe.Final(3, "recovers");
        await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(500)));
        probe.Clock.Advance(499);
        Assert.Equal(2, probe.Translator.CallCount);
        probe.Clock.Advance(1);
        var recovered = await probe.Next();
        Assert.Equal(3, recovered.Id);
        Assert.True(recovered.IsFinal);

        probe.Partial(4, "four five six");
        probe.Clock.Advance(700);
        Assert.Equal(4, (await probe.Next()).Id);
    }

    [Fact]
    public async Task Partial_only_provider_failure_publishes_partial_unavailable_then_final_succeeds()
    {
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, _) =>
            request.IsPartial ? throw new InvalidOperationException("partial failure") : Task.CompletedTask);

        probe.Partial(1, "one two three");
        probe.Clock.Advance(700);
        var partialUnavailable = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(1, null, false, TranslationUnavailableReason.ProviderError),
            partialUnavailable);

        probe.Final(1, "one two three");
        await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(250)));
        probe.Clock.Advance(250);
        var finalTranslation = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three", true, null), finalTranslation);
        Assert.False(probe.HasNotice);
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

    [Fact]
    public async Task Final_provider_failure_publishes_final_unavailable_once_and_retries_only_on_next_final()
    {
        await using var probe = new SchedulerProbe();
        probe.Translator.WhenSource("fails once", new InvalidOperationException("boom"));

        probe.Final(1, "fails once");
        var unavailable = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(1, null, true, TranslationUnavailableReason.ProviderError), unavailable);

        probe.Clock.Advance(5_000);
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);
        Assert.Equal(0, probe.Clock.ActiveTimers);

        probe.Final(2, "next final succeeds");
        var recovered = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] next final succeeds", true, null), recovered);
        Assert.Equal(2, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task Earlier_in_flight_final_success_does_not_clear_a_newer_provider_failure()
    {
        var holdEarlier = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
            request.SourceText == "earlier final" ? holdEarlier.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Translator.WhenSource("fails", new InvalidOperationException("provider down"));

        probe.Final(1, "earlier final");
        Assert.Equal("earlier final", (await probe.Started()).SourceText);
        probe.Final(2, "fails");
        Assert.Equal(new SchedulerProbe.Notice(2, null, true, TranslationUnavailableReason.ProviderError),
            await probe.Next());

        holdEarlier.SetResult();
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] earlier final", true, null), await probe.Next());

        probe.Partial(3, "one two three");
        Assert.Equal(0, probe.Clock.ActiveTimers);
        probe.Clock.Advance(700);
        Assert.Equal(2, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Suppressed_partial_returning_late_does_not_clear_a_concurrent_provider_failure()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, _) =>
            request.IsPartial ? hold.Task : Task.CompletedTask);
        probe.Translator.WhenSource("fails", new InvalidOperationException("provider down"));

        probe.Partial(10, "one two three");
        probe.Clock.Advance(700);
        Assert.True((await probe.Started()).IsPartial);
        probe.Final(9, "fails");
        Assert.Equal(new SchedulerProbe.Notice(9, null, true, TranslationUnavailableReason.ProviderError),
            await probe.Next());
        hold.SetResult();

        // The prefix still shows (its segment has no final translation yet), but it does not end the backoff.
        Assert.Equal(new SchedulerProbe.Notice(10, "[vi] one two three", false, null), await probe.Next());
        await SchedulerProbe.Within(probe.Clock.WaitForDisarmedAsync());
        Assert.False(probe.HasNotice);

        probe.Partial(10, "one two three four five six");
        Assert.Equal(0, probe.Clock.ActiveTimers);
        probe.Clock.Advance(700);
        Assert.Equal(2, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Validation_failure_and_same_language_leave_source_only_and_context_intact()
    {
        await using var probe = new SchedulerProbe();
        probe.Translator.EnqueueResult(TranslationResult.FailedValidation("untrusted output"));
        probe.Final(1, "bad output");
        Assert.Equal(TranslationUnavailableReason.InvalidOutput, (await probe.Next()).Reason);
        probe.Final(2, "same language", " VI ");
        probe.Final(3, "translate me", null);
        var notice = await probe.Next();
        Assert.Equal(3, notice.Id);
        Assert.True(notice.IsFinal);
        Assert.Equal(2, probe.Translator.CallCount);
        var request = probe.Translator.Calls[1].Request;
        Assert.Equal("auto", request.SourceLanguage);
        Assert.Equal(new[] { "bad output", "same language" }, request.ContextFinals);
    }

    [Fact]
    public async Task Whitespace_only_success_is_invalid_output_and_allows_an_immediate_retry()
    {
        await using var probe = new SchedulerProbe();
        probe.Translator.EnqueueResult(new TranslationResult(TranslationStatus.Success, " \t "));
        probe.Partial(1, "one two three");
        probe.Clock.Advance(700);
        Assert.Equal(new SchedulerProbe.Notice(1, null, false, TranslationUnavailableReason.InvalidOutput),
            await probe.Next());

        probe.Translator.EnqueueResult(new TranslationResult(TranslationStatus.Success, " \t "));
        probe.Final(1, "translate me");
        Assert.Equal(new SchedulerProbe.Notice(1, null, true, TranslationUnavailableReason.InvalidOutput),
            await probe.Next());

        probe.Final(2, "translate me");
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] translate me", true, null), await probe.Next());
        Assert.Equal(3, probe.Translator.CallCount);
    }

    [Fact]
    public void Automatic_target_language_is_rejected()
    {
        var exception = Assert.Throws<ArgumentException>(() => new TranslationScheduler(new FakeTranslator(), " AuTo "));
        Assert.Equal("targetLanguage", exception.ParamName);
    }

    [Theory]
    [InlineData(TranslatorKind.Local, 8, 1)]
    [InlineData(TranslatorKind.Remote, 8, 3)]
    [InlineData(TranslatorKind.Remote, 1, 1)]
    public async Task Provider_kind_and_advertised_concurrency_bound_translator_calls(
        TranslatorKind kind, int advertised, int expected)
    {
        var release = SchedulerProbe.Gate();
        int inFlight = 0;
        int peak = 0;
        object gate = new();
        await using var probe = new SchedulerProbe(kind, concurrency: advertised, gate: async (_, token) =>
        {
            lock (gate)
            {
                peak = Math.Max(peak, ++inFlight);
            }

            try
            {
                await release.Task.WaitAsync(token);
            }
            finally
            {
                lock (gate)
                {
                    inFlight--;
                }
            }
        });
        for (int id = 1; id <= expected; id++)
        {
            probe.Final(id, $"caption {id}");
            await probe.Started();
        }

        for (int id = expected + 1; id <= 24; id++)
        {
            probe.Final(id, $"caption {id}");
        }

        // A gate signals just before returning to the fake. A scheduler event
        // cannot complete while all provider calls are held.
        Assert.False(probe.HasNotice);
        release.SetResult();
        for (int index = 0; index <= expected; index++)
        {
            Assert.True((await probe.Next()).IsFinal);
        }

        Assert.Equal(expected, peak);
    }

    [Theory]
    [InlineData(1_200, false)]
    [InlineData(1_201, false)] // stale, but still inside the one-call rescue window
    [InlineData(3_000, false)]
    [InlineData(3_001, true)]
    public async Task Only_the_newest_pending_final_survives_and_expires_after_the_rescue_window_if_a_newer_segment_exists(
        int elapsed, bool stale)
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, token) =>
            request.SourceText == "held" ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Final(0, "held");
        await probe.Started();

        for (int id = 1; id <= 130; id++)
        {
            probe.Final(id, $"caption {id}");
        }

        probe.Partial(131, "the newest partial");
        probe.Clock.Advance(elapsed);
        hold.SetResult();
        Assert.Equal(0, (await probe.Next()).Id);
        if (!stale)
        {
            Assert.Equal(130, (await probe.Next()).Id);
        }

        Assert.Equal(new SchedulerProbe.Notice(131, "[vi] the newest partial", false, null), await probe.Next());
        Assert.Equal(stale ? 130 : 129, probe.Scheduler.GetMetrics().DroppedStaleChunks);
        Assert.Equal(stale ? 2 : 3, probe.Translator.CallCount);
    }

    [Fact]
    public async Task Only_the_newest_partial_segment_survives_coalescing()
    {
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, partials: false);
        probe.Partial(4, "an old partial");
        probe.Partial(5, "the newest partial");
        probe.Partial(4, "late partial from old segment");
        probe.Clock.Advance(700);
        var notice = await probe.Next();
        Assert.Equal(5, notice.Id);
        Assert.False(notice.IsFinal);
        Assert.Equal("the newest partial", Assert.Single(probe.Translator.Calls).Request.SourceText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handler_can_stop_or_dispose_while_another_call_is_running(bool dispose)
    {
        var heldCall = SchedulerProbe.Gate();
        var handlerReturned = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
        {
            if (request.SourceText != "held")
            {
                return Task.CompletedTask;
            }

            heldCall.SetResult();
            return Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        });
        probe.Scheduler.TranslationUpdated += _ => throw new InvalidOperationException("subscriber failure");
        probe.Scheduler.TranslationUpdated += _ =>
        {
            if (dispose)
            {
                WaitSynchronously(probe.Scheduler.DisposeAsync().AsTask());
            }
            else
            {
                WaitSynchronously(probe.Scheduler.StopAsync());
            }

            handlerReturned.SetResult();
        };

        probe.Final(1, "held");
        await SchedulerProbe.Within(heldCall.Task);
        probe.Final(2, "stop now");
        await SchedulerProbe.Within(handlerReturned.Task);
        await SchedulerProbe.Within(probe.Scheduler.StopAsync());
        await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());

        Assert.Contains(probe.Translator.Calls, call => call.WasCancelled && call.Request.SourceText == "held");
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-1000)]
    public void Invalid_request_deadline_is_rejected(int milliseconds)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TranslationScheduler(new FakeTranslator(), "vi", requestDeadline: TimeSpan.FromMilliseconds(milliseconds)));
        Assert.Equal("requestDeadline", exception.ParamName);
    }

    [Theory]
    [InlineData(TranslatorKind.Local)]
    [InlineData(TranslatorKind.Remote)]
    public async Task Hung_final_times_out_after_deadline_and_later_finals_continue(TranslatorKind kind)
    {
        var hung = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(kind, gate: (request, _) =>
            request.SourceText == "hung final" ? hung.Task : Task.CompletedTask);

        probe.Final(1, "hung final");
        Assert.Equal("hung final", (await probe.Started()).SourceText);
        Assert.Equal(1, probe.Clock.ActiveTimers);

        probe.Clock.Advance((int)TranslationScheduler.DefaultRequestDeadline.TotalMilliseconds - 1);
        Assert.False(probe.HasNotice);
        Assert.Equal(1, probe.Clock.ActiveTimers);

        probe.Clock.Advance(1);
        var timedOut = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(1, null, true, TranslationUnavailableReason.Timeout), timedOut);
        Assert.Equal(0, probe.Clock.ActiveTimers);

        if (kind == TranslatorKind.Local)
        {
            // The abandoned call still holds the only local slot: refuse instead of starting a second call.
            probe.Final(2, "refused final");
            Assert.Equal(new SchedulerProbe.Notice(2, null, true, TranslationUnavailableReason.Stalled),
                await probe.Next());
            Assert.Equal(1, probe.Translator.CallCount);
            hung.SetResult();
            await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());
        }

        probe.Final(3, "later final");
        await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(250)));
        probe.Clock.Advance(249);
        Assert.Equal(1, probe.Translator.CallCount);
        probe.Clock.Advance(1);

        var recovered = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(3, "[vi] later final", true, null), recovered);
        Assert.Equal(2, probe.Translator.CallCount);
        Assert.Equal(0, probe.Clock.ActiveTimers);

        hung.TrySetResult();
    }

    [Fact]
    public async Task Custom_request_deadline_is_enforced_for_hung_partial_and_recovers_on_next_final()
    {
        var hungPartial = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(
            gate: (request, _) => request.SourceText == "one two three" ? hungPartial.Task : Task.CompletedTask,
            requestDeadline: TimeSpan.FromSeconds(2));

        probe.Partial(1, "one two three");
        probe.Clock.Advance(700);
        Assert.Equal("one two three", (await probe.Started()).SourceText);

        probe.Clock.Advance(1_999);
        Assert.False(probe.HasNotice);
        probe.Clock.Advance(1);
        Assert.Equal(new SchedulerProbe.Notice(1, null, false, TranslationUnavailableReason.Timeout),
            await probe.Next());
        Assert.Equal(0, probe.Clock.ActiveTimers);

        hungPartial.SetResult();
        await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());
        probe.Final(1, "final one");
        await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(250)));
        probe.Clock.Advance(250);
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] final one", true, null), await probe.Next());

        probe.Partial(2, "four five six");
        probe.Clock.Advance(700);
        var nextPartial = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] four five six", false, null), nextPartial);
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

    [Theory]
    [InlineData(TranslatorKind.Local)]
    [InlineData(TranslatorKind.Remote)]
    public async Task Hung_prefix_is_abandoned_at_its_deadline_and_the_newest_prefix_follows(TranslatorKind kind)
    {
        int inFlight = 0;
        int peak = 0;
        var hungPartial = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(kind,
            gate: async (request, _) =>
            {
                int current = Interlocked.Increment(ref inFlight);
                InterlockedMax(ref peak, current);
                try
                {
                    if (request.SourceText == "one two three")
                    {
                        await hungPartial.Task;
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            },
            requestDeadline: TimeSpan.FromSeconds(2));

        probe.Partial(1, "one two three");
        Assert.Equal("one two three", (await probe.Started()).SourceText);

        probe.Clock.Advance(1_200);
        probe.Partial(2, "four five six");
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);

        probe.Clock.Advance(799);
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);

        int timerChangesBeforeDeadline = probe.Clock.TimerChanges;
        probe.Clock.Advance(1);
        if (kind == TranslatorKind.Local)
        {
            // The abandoned prefix still occupies the single local slot; the next prefix waits for its return.
            await SchedulerProbe.Within(probe.Clock.WaitForTimerChangeAsync(timerChangesBeforeDeadline));
            Assert.Equal(1, probe.Translator.CallCount);
            Assert.False(probe.HasNotice);
            hungPartial.SetResult();
        }

        Assert.Equal("four five six", (await probe.Started()).SourceText);
        var notice = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] four five six", false, null), notice);
        Assert.False(probe.HasNotice);
        Assert.Equal(kind == TranslatorKind.Local ? 1 : 2, Volatile.Read(ref peak));

        hungPartial.TrySetResult();
    }

    [Fact]
    public async Task Late_result_after_deadline_is_discarded_and_never_cached()
    {
        var clock = new SchedulerProbe.ClockForScheduler();
        var lateResult = new TaskCompletionSource<TranslationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new TokenIgnoringTranslator(lateResult.Task);
        var notices = new List<TranslationUpdatedEvent>();
        var unavailable = new List<TranslationUnavailableEvent>();
        var timedOut = SchedulerProbe.Gate();
        var published = SchedulerProbe.Gate();
        await using var scheduler = new TranslationScheduler(translator, "vi", timeProvider: clock,
            requestDeadline: TimeSpan.FromSeconds(2));
        scheduler.TranslationUnavailable += notice =>
        {
            unavailable.Add(notice);
            timedOut.TrySetResult();
        };
        scheduler.TranslationUpdated += notice =>
        {
            notices.Add(notice);
            published.TrySetResult();
        };

        scheduler.OnFinal(1, "same text", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");
        await SchedulerProbe.Within(translator.FirstStarted);
        clock.Advance(2_000);
        await SchedulerProbe.Within(timedOut.Task);
        Assert.Equal(new TranslationUnavailableEvent(1, TranslationUnavailableReason.Timeout, true),
            Assert.Single(unavailable));

        // The provider ignored cancellation and now returns a successful late result.
        lateResult.SetResult(TranslationResult.Succeeded("late same text"));
        await SchedulerProbe.Within(scheduler.WhenProviderCallsDrained());
        Assert.Empty(notices);

        clock.Advance(250);
        scheduler.OnFinal(2, "same text", TimeSpan.Zero, TimeSpan.FromSeconds(1), "en");
        await SchedulerProbe.Within(published.Task);
        Assert.Equal(new TranslationUpdatedEvent(2, "fresh same text", true), Assert.Single(notices));
        Assert.Equal(2, translator.Calls);
        Assert.Single(unavailable);
    }

    [Fact]
    public async Task Token_honouring_provider_is_cancelled_promptly_on_deadline_and_releases_its_slot()
    {
        const int totalTimeouts = 6;
        CancellationToken lastToken = default;
        await using var probe = new SchedulerProbe(
            gate: (request, token) =>
            {
                if (!request.SourceText.StartsWith("hang ", StringComparison.Ordinal))
                {
                    return Task.CompletedTask;
                }

                lastToken = token;
                return Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            },
            requestDeadline: TimeSpan.FromSeconds(1));

        for (int i = 1; i <= totalTimeouts; i++)
        {
            probe.Final(i, $"hang {i}");
            if (i > 1)
            {
                int backoffMs = 250 << Math.Min(i - 2, 3);
                await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(backoffMs)));
                probe.Clock.Advance(backoffMs);
            }

            await probe.Started();
            probe.Clock.Advance(1_000);
            Assert.Equal(new SchedulerProbe.Notice(i, null, true, TranslationUnavailableReason.Timeout),
                await probe.Next());
            Assert.True(lastToken.IsCancellationRequested);
            // The cancelled call unwinds on its own and gives its slot back without any further time passing.
            await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());
        }

        probe.Final(totalTimeouts + 1, "healthy final");
        await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(2_000)));
        probe.Clock.Advance(2_000);
        var recovered = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(totalTimeouts + 1, "[vi] healthy final", true, null), recovered);
        Assert.Equal(totalTimeouts + 1, probe.Translator.CallCount);
        Assert.Equal(totalTimeouts, probe.Translator.Calls.Count(c => c.WasCancelled));
    }

    [Fact]
    public async Task Local_translator_never_runs_two_calls_across_repeated_timeouts_and_refuses_finals_while_stalled()
    {
        const int rounds = 4;
        var hung = new TaskCompletionSource[rounds];
        for (int round = 0; round < rounds; round++)
        {
            hung[round] = SchedulerProbe.Gate();
        }

        int inFlight = 0;
        int peak = 0;
        await using var probe = new SchedulerProbe(TranslatorKind.Local,
            gate: async (request, _) =>
            {
                InterlockedMax(ref peak, Interlocked.Increment(ref inFlight));
                try
                {
                    if (request.SourceText.StartsWith("hang ", StringComparison.Ordinal))
                    {
                        // Ignores its token: only the test can make this call return.
                        await hung[int.Parse(request.SourceText.AsSpan(5), CultureInfo.InvariantCulture)].Task;
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            },
            requestDeadline: TimeSpan.FromSeconds(1));

        for (int round = 0; round < rounds; round++)
        {
            int id = (round * 10) + 1;
            probe.Final(id, $"hang {round}");
            Assert.Equal($"hang {round}", (await probe.Started()).SourceText);

            // Only the latest queued final is reported stalled once the active call is abandoned.
            probe.Final(id + 1, $"queued {round}");
            probe.Final(id + 2, $"queued again {round}");
            probe.Clock.Advance(1_000);
            Assert.Equal(new SchedulerProbe.Notice(id, null, true, TranslationUnavailableReason.Timeout),
                await probe.Next());
            Assert.Equal(new SchedulerProbe.Notice(id + 2, null, true, TranslationUnavailableReason.Stalled),
                await probe.Next());

            probe.Final(id + 3, $"refused {round}");
            Assert.Equal(new SchedulerProbe.Notice(id + 3, null, true, TranslationUnavailableReason.Stalled),
                await probe.Next());
            Assert.Equal(round + 1, probe.Translator.CallCount);
            Assert.Equal(0, probe.Clock.ActiveTimers);

            hung[round].SetResult();
            await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());
            probe.Clock.Advance(10_000);
        }

        probe.Final(100, "healthy final");
        Assert.Equal(new SchedulerProbe.Notice(100, "[vi] healthy final", true, null), await probe.Next());
        Assert.Equal(rounds + 1, probe.Translator.CallCount);
        Assert.Equal(1, Volatile.Read(ref peak));
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task Remote_translator_counts_abandoned_calls_against_its_two_slots_and_recovers_when_they_return()
    {
        var hang1 = SchedulerProbe.Gate();
        var hang2 = SchedulerProbe.Gate();
        var hang3 = SchedulerProbe.Gate();
        int inFlight = 0;
        int peak = 0;
        await using var probe = new SchedulerProbe(TranslatorKind.Remote,
            gate: async (request, _) =>
            {
                InterlockedMax(ref peak, Interlocked.Increment(ref inFlight));
                try
                {
                    // Each held call ignores its token.
                    await (request.SourceText switch
                    {
                        "hang 1" => hang1.Task,
                        "hang 2" => hang2.Task,
                        "hang 3" => hang3.Task,
                        _ => Task.CompletedTask,
                    });
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            },
            requestDeadline: TimeSpan.FromSeconds(1));

        probe.Final(1, "hang 1");
        Assert.Equal("hang 1", (await probe.Started()).SourceText);
        probe.Clock.Advance(500);
        probe.Final(2, "hang 2");
        Assert.Equal("hang 2", (await probe.Started()).SourceText);

        probe.Clock.Advance(500);
        Assert.Equal(new SchedulerProbe.Notice(1, null, true, TranslationUnavailableReason.Timeout), await probe.Next());

        // One abandoned call plus one active call fill both slots: the next final waits, past its backoff.
        probe.Final(3, "hang 3");
        probe.Clock.Advance(250);
        Assert.Equal(2, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);

        hang1.SetResult();
        Assert.Equal("hang 3", (await probe.Started()).SourceText);
        Assert.Equal(3, probe.Translator.CallCount);

        probe.Final(4, "waits then refused");
        probe.Clock.Advance(250);
        Assert.Equal(new SchedulerProbe.Notice(2, null, true, TranslationUnavailableReason.Timeout), await probe.Next());
        probe.Clock.Advance(750);
        Assert.Equal(new SchedulerProbe.Notice(3, null, true, TranslationUnavailableReason.Timeout), await probe.Next());
        Assert.Equal(new SchedulerProbe.Notice(4, null, true, TranslationUnavailableReason.Stalled), await probe.Next());
        Assert.Equal(3, probe.Translator.CallCount);

        hang2.SetResult();
        hang3.SetResult();
        await SchedulerProbe.Within(probe.Scheduler.WhenProviderCallsDrained());
        probe.Clock.Advance(10_000);
        probe.Final(5, "healthy final");
        Assert.Equal(new SchedulerProbe.Notice(5, "[vi] healthy final", true, null), await probe.Next());
        Assert.Equal(4, probe.Translator.CallCount);
        Assert.Equal(2, Volatile.Read(ref peak));
        Assert.False(probe.HasNotice);
    }

    [Theory]
    [InlineData(TranslatorKind.Local, false)]
    [InlineData(TranslatorKind.Local, true)]
    [InlineData(TranslatorKind.Remote, false)]
    [InlineData(TranslatorKind.Remote, true)]
    public async Task Stop_or_dispose_abandons_a_token_ignoring_call_before_its_deadline_and_publishes_nothing_after(
        TranslatorKind kind, bool dispose)
    {
        var hung = SchedulerProbe.Gate();
        var unobserved = new List<Exception>();
        void OnUnobserved(object? _, UnobservedTaskExceptionEventArgs args)
        {
            lock (unobserved)
            {
                unobserved.Add(args.Exception);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var probe = new SchedulerProbe(kind,
                gate: (request, token) => request.SourceText switch
                {
                    "ignores token" => hung.Task,
                    "honours token" => hung.Task.WaitAsync(token),
                    _ => Task.CompletedTask,
                });

            probe.Final(1, "ignores token");
            await probe.Started();
            int calls = 1;
            if (kind == TranslatorKind.Remote)
            {
                probe.Final(2, "honours token");
                await probe.Started();
                calls = 2;
            }

            // Well before the 10 s deadline: Stop must not wait for it.
            probe.Clock.Advance(3_000);
            Task drained = probe.Scheduler.WhenProviderCallsDrained();
            Assert.False(drained.IsCompleted);

            await SchedulerProbe.Within(dispose ? probe.Scheduler.DisposeAsync().AsTask() : probe.Scheduler.StopAsync());
            Assert.Equal(0, probe.Clock.ActiveTimers);
            Assert.False(drained.IsCompleted);

            probe.Final(3, "after stop");
            probe.Partial(4, "one two three");
            hung.SetResult();
            await SchedulerProbe.Within(drained);

            Assert.False(probe.HasNotice);
            Assert.Equal(calls, probe.Translator.CallCount);
            Assert.Equal(0, probe.Clock.ActiveTimers);
            await SchedulerProbe.Within(probe.Scheduler.StopAsync());

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            hung.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_or_dispose_with_abandoned_flights_finishes_promptly_with_no_unobserved_exceptions(bool dispose)
    {
        var hungNever = SchedulerProbe.Gate();
        var hungFaultLate = SchedulerProbe.Gate();
        var unobserved = new List<Exception>();
        void OnUnobserved(object? _, UnobservedTaskExceptionEventArgs args)
        {
            lock (unobserved)
            {
                unobserved.Add(args.Exception);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var probe = new SchedulerProbe(TranslatorKind.Remote,
                gate: async (request, token) =>
                {
                    token.Register(() => throw new InvalidOperationException("callback boom"));
                    if (request.SourceText == "hang forever")
                    {
                        await hungNever.Task;
                    }
                    else
                    {
                        await hungFaultLate.Task;
                        throw new InvalidOperationException("late provider boom");
                    }
                },
                requestDeadline: TimeSpan.FromSeconds(1));

            probe.Final(1, "hang forever");
            await probe.Started();
            probe.Final(2, "hang then fault");
            await probe.Started();

            probe.Clock.Advance(1_000);
            var first = await probe.Next();
            var second = await probe.Next();
            Assert.Equal(TranslationUnavailableReason.Timeout, first.Reason);
            Assert.Equal(TranslationUnavailableReason.Timeout, second.Reason);

            // Stop or dispose must complete promptly without releasing either abandoned gate.
            if (dispose)
            {
                await SchedulerProbe.Within(probe.Scheduler.DisposeAsync().AsTask());
            }
            else
            {
                await SchedulerProbe.Within(probe.Scheduler.StopAsync());
            }

            Assert.Equal(0, probe.Clock.ActiveTimers);

            // Release the late-faulting flight after stop; its exception must be observed and discarded.
            hungFaultLate.SetResult();
            await Task.Yield();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.Empty(unobserved);
            Assert.False(probe.HasNotice);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            hungNever.TrySetResult();
        }
    }

    [Theory]
    [InlineData(TranslatorKind.Local)]
    [InlineData(TranslatorKind.Remote)]
    public async Task Late_final_and_in_flight_prefix_both_complete(TranslatorKind kind)
    {
        var holdPartial = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(kind, gate: (request, _) =>
            request.IsPartial ? holdPartial.Task : Task.CompletedTask);

        probe.Partial(2, "partial two words");
        Assert.Equal("partial two words", (await probe.Started()).SourceText);
        probe.Clock.Advance(700);

        probe.Final(1, "late final one");
        holdPartial.SetResult();

        SchedulerProbe.Notice[] updates = [await probe.Next(), await probe.Next()];
        Assert.Contains(new SchedulerProbe.Notice(1, "[vi] late final one", true, null), updates);
        Assert.Contains(new SchedulerProbe.Notice(2, "[vi] partial two words", false, null), updates);
        Assert.DoesNotContain(probe.Translator.Calls, static call => call.WasCancelled);
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task A_final_drops_the_pending_prefix_of_its_segment()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, _) =>
            request.SourceText == "running prefix words" ? hold.Task : Task.CompletedTask);
        probe.Partial(1, "running prefix words");
        Assert.Equal("running prefix words", (await probe.Started()).SourceText);
        probe.Partial(1, "pending prefix words");
        probe.Final(1, "final one.");
        hold.SetResult();

        // The superseded running local prefix is suppressed once the final arrives; the pending prefix never starts.
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] final one.", true, null), await probe.Next());
        probe.Clock.Advance(2_000);
        Assert.Equal(2, probe.Translator.CallCount);
        Assert.DoesNotContain(probe.Translator.Calls, static call => call.Request.SourceText == "pending prefix words");
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task Advancing_segment_while_a_prefix_runs_still_delivers_the_queued_final_first()
    {
        var holdPartial = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, _) =>
            request.SourceText == "one two three" ? holdPartial.Task : Task.CompletedTask);

        probe.Partial(1, "one two three");
        Assert.True((await probe.Started()).IsPartial);

        probe.Final(1, "final one");
        probe.Partial(2, "hi there friend");
        holdPartial.SetResult();

        // The superseded local prefix is preempted/suppressed, and the queued final still runs ahead of segment 2's partial.
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] final one", true, null), await probe.Next());
        probe.Clock.Advance(2_000);
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] hi there friend", false, null), await probe.Next());
        Assert.False(probe.HasNotice);
    }

    private const string Seg10Prefix = "but if you go back to the eighties we had expert systems where you hand coded rules";

    // Reproduces NASA seg 10: a completed covering prefix exists for segment 2, then a slow non-preemptible prior
    // final holds the single local slot so segment 2's final ages past MaxFreshnessAge while segment 3 is live.
    private static async Task<SchedulerProbe> StaleSeg10Async(string finalText, int ageMs)
    {
        var holdEarlierFinal = SchedulerProbe.Gate();
        var probe = new SchedulerProbe(
            TranslatorKind.Local,
            partials: true,
            gate: (request, _) => request.IsPartial == false && request.SourceText == "earlier blocking final."
                ? holdEarlierFinal.Task
                : Task.CompletedTask);

        // Segment 2's live prefix finishes first so _lastPrefixTranslation holds the covering prefix.
        probe.Partial(2, Seg10Prefix);
        Assert.Equal(Seg10Prefix, (await probe.Started()).SourceText);
        Assert.Equal(new SchedulerProbe.Notice(2, $"[vi] {Seg10Prefix}", false, null), await probe.Next());

        // An earlier final (segment 1) occupies the single local slot (finals are never preempted).
        probe.Final(1, "earlier blocking final.");
        Assert.Equal("earlier blocking final.", (await probe.Started()).SourceText);

        probe.Final(2, finalText);
        probe.Partial(3, "it would sometimes misbehave");
        probe.Clock.Advance(ageMs);
        holdEarlierFinal.SetResult();
        return probe;
    }

    [Fact]
    public async Task Stale_final_inside_the_rescue_window_gets_one_real_call_instead_of_being_dropped()
    {
        const string finalText = Seg10Prefix + " by hand and the software went outside those controls";
        await using SchedulerProbe probe = await StaleSeg10Async(
            finalText, (int)TranslationScheduler.MaxFreshnessAge.TotalMilliseconds + 250);

        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] earlier blocking final.", true, null), await probe.Next());
        SchedulerProbe.Notice final = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(2, $"[vi] {finalText}", true, null), final);
        Assert.Equal(0, probe.Scheduler.GetMetrics().DroppedStaleChunks);
        Assert.Equal(2, probe.Scheduler.GetMetrics().CompletedFinals);

        // The live segment's prefix still runs right after the single rescue call.
        Assert.Equal(new SchedulerProbe.Notice(3, "[vi] it would sometimes misbehave", false, null), await probe.Next());
        Assert.Equal(4, probe.Translator.CallCount);
    }

    [Theory]
    [InlineData(Seg10Prefix + ".", true)] // same words: the covering prefix is reused (was dropped before)
    [InlineData(Seg10Prefix + " by hand", true)] // word prefix covering most of the final
    [InlineData(Seg10Prefix + " by hand and then the software went outside of all of those controls entirely", false)] // < 60 %
    [InlineData("so if you go back to the eighties we had expert systems where you hand coded rules by hand", false)] // not a prefix
    public async Task Stale_final_past_the_rescue_window_retains_a_covering_prefix_translation_or_is_dropped(
        string finalText, bool retained)
    {
        await using SchedulerProbe probe = await StaleSeg10Async(
            finalText, (int)TranslationScheduler.MaxStaleFinalRescueAge.TotalMilliseconds + 1);

        var expectedFinal1 = new SchedulerProbe.Notice(1, "[vi] earlier blocking final.", true, null);
        if (retained)
        {
            // Past the rescue window, resolving stale final 2 via its covering prefix needs zero provider calls and
            // can publish before or after final 1's provider continuation delivers its notice.
            SchedulerProbe.Notice[] firstTwo = [await probe.Next(), await probe.Next()];
            var expectedFinal2 = new SchedulerProbe.Notice(2, $"[vi] {Seg10Prefix}", true, null);
            Assert.Equal(1, firstTwo.Count(n => n == expectedFinal1));
            Assert.Equal(1, firstTwo.Count(n => n == expectedFinal2));
        }
        else
        {
            Assert.Equal(expectedFinal1, await probe.Next());
        }

        Assert.Equal(new SchedulerProbe.Notice(3, "[vi] it would sometimes misbehave", false, null), await probe.Next());
        Assert.Equal(retained ? 0 : 1, probe.Scheduler.GetMetrics().DroppedStaleChunks);
        Assert.Equal(retained ? 2 : 1, probe.Scheduler.GetMetrics().CompletedFinals);
        Assert.Equal(3, probe.Translator.CallCount); // prefix(2) + final(1) + live prefix(3): no call for the stale final
    }

    [Theory]
    [InlineData("hand coded", "Hand coded rules.", 0.6, true)]
    [InlineData("hand coded rules", "hand-coded rules!", 1.0, true)]
    [InlineData("hand cod", "hand coded rules", 0.1, false)] // ends inside a word of the final
    [InlineData("hand coded", "hand made rules", 0.1, false)]
    [InlineData("", "anything", 0.0, false)]
    [InlineData("a b", "a b c d e f g h", 0.6, false)]
    public void IsCoveringWordPrefix_matches_letters_and_digits_on_word_boundaries(
        string prefix, string final, double minCoverage, bool expected) =>
        Assert.Equal(expected, TranslationScheduler.IsCoveringWordPrefix(prefix, final, minCoverage));

    private static void WaitSynchronously(Task task) => task.GetAwaiter().GetResult();

    private sealed class TokenIgnoringTranslator(Task<TranslationResult> firstCall) : ITranslator
    {
        private readonly TaskCompletionSource _firstStarted = SchedulerProbe.Gate();
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task FirstStarted => _firstStarted.Task;

        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Local, canAffordPartials: true, maxConcurrency: 1);

        public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) != 1)
            {
                return new(TranslationResult.Succeeded($"fresh {request.SourceText}"));
            }

            _firstStarted.SetResult();
            return new(firstCall);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }
}
