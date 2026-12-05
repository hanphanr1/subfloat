using System.Globalization;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

public sealed class TranslationSchedulerTests
{
    [Fact]
    public async Task Finals_are_all_published_with_newest_queued_first_and_context_in_input_order()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, token) =>
            request.SourceText == "first" ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Final(10, "first");
        await probe.Started();
        probe.Final(20, "second");
        probe.Final(30, "third");
        probe.Final(40, "fourth");
        hold.SetResult();

        foreach (int id in new[] { 10, 40, 30, 20 })
        {
            var notice = await probe.Next();
            Assert.Equal(id, notice.Id);
            Assert.True(notice.IsFinal);
        }

        Assert.Equal(new[] { "second", "third" }, probe.Translator.Calls[1].Request.ContextFinals);
        Assert.Equal(new[] { "first", "second" }, probe.Translator.Calls[2].Request.ContextFinals);
        Assert.Equal(new[] { "first" }, probe.Translator.Calls[3].Request.ContextFinals);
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
    public async Task Remote_partial_starts_only_after_the_earlier_final_is_published()
    {
        var releaseFinal = SchedulerProbe.Gate();
        var finalPublished = SchedulerProbe.Gate();
        var partialStartedAfterFinal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
        {
            if (!request.IsPartial)
            {
                return releaseFinal.Task.WaitAsync(token);
            }

            partialStartedAfterFinal.SetResult(finalPublished.Task.IsCompleted);
            return Task.CompletedTask;
        });
        probe.Scheduler.TranslationUpdated += update =>
        {
            if (update.IsFinal)
            {
                finalPublished.SetResult();
            }
        };

        probe.Final(1, "first final");
        Assert.False((await probe.Started()).IsPartial);
        int timerChangesBeforePartial = probe.Clock.TimerChanges;
        probe.Partial(2, "one two three");
        Assert.Equal(timerChangesBeforePartial, probe.Clock.TimerChanges);
        probe.Clock.Advance(700);
        Assert.Equal(1, probe.Clock.ActiveTimers);
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);
        releaseFinal.SetResult();

        Assert.True(await SchedulerProbe.Within(partialStartedAfterFinal.Task));
        var final = await probe.Next();
        Assert.Equal(1, final.Id);
        Assert.True(final.IsFinal);
        var partial = await probe.Next();
        Assert.Equal(2, partial.Id);
        Assert.False(partial.IsFinal);
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

    [Fact]
    public async Task Remote_cached_partial_and_remaining_debounce_wait_for_in_flight_final()
    {
        var releaseSecondFinal = SchedulerProbe.Gate();
        var releaseEarlyFinal = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) => request.SourceText switch
        {
            "held final" => releaseSecondFinal.Task.WaitAsync(token),
            "early final" => releaseEarlyFinal.Task.WaitAsync(token),
            _ => Task.CompletedTask,
        });

        probe.Final(1, "cached three words");
        Assert.Equal("cached three words", (await probe.Started()).SourceText);
        Assert.Equal(1, (await probe.Next()).Id);

        probe.Final(2, "held final");
        Assert.Equal("held final", (await probe.Started()).SourceText);
        probe.Partial(3, "cached three words");
        probe.Clock.Advance(700);
        Assert.Equal(1, probe.Clock.ActiveTimers);
        Assert.False(probe.HasNotice);
        releaseSecondFinal.SetResult();

        var secondFinal = await probe.Next();
        Assert.Equal(2, secondFinal.Id);
        Assert.True(secondFinal.IsFinal);
        var cachedPartial = await probe.Next();
        Assert.Equal(3, cachedPartial.Id);
        Assert.False(cachedPartial.IsFinal);
        Assert.Equal(2, probe.Translator.CallCount);

        probe.Final(4, "early final");
        Assert.Equal("early final", (await probe.Started()).SourceText);
        probe.Partial(5, "one two three");
        probe.Clock.Advance(300);
        releaseEarlyFinal.SetResult();

        Assert.Equal(4, (await probe.Next()).Id);
        await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(400)));
        probe.Clock.Advance(399);
        Assert.Equal(3, probe.Translator.CallCount);
        probe.Clock.Advance(1);
        Assert.Equal("one two three", (await probe.Started()).SourceText);
        var delayedPartial = await probe.Next();
        Assert.Equal(5, delayedPartial.Id);
        Assert.False(delayedPartial.IsFinal);
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

    [Fact]
    public async Task Debounce_waits_700_ms_from_latest_revision_and_requires_three_additional_words()
    {
        await using var probe = new SchedulerProbe();
        probe.Partial(1, "one two");
        probe.Clock.Advance(1_000);
        Assert.Equal(0, probe.Clock.ActiveTimers);
        Assert.Equal(0, probe.Translator.CallCount);

        probe.Partial(1, "one two three");
        probe.Clock.Advance(400);
        probe.Partial(1, "one two three four");
        probe.Clock.Advance(699);
        Assert.Equal(1, probe.Clock.ActiveTimers);
        Assert.Equal(0, probe.Translator.CallCount);
        probe.Clock.Advance(1);
        Assert.Equal("one two three four", (await probe.Started()).SourceText);
        Assert.False((await probe.Next()).IsFinal);

        probe.Partial(1, "one two three four five six");
        probe.Clock.Advance(1_000);
        Assert.Equal(0, probe.Clock.ActiveTimers);
        Assert.Equal(1, probe.Translator.CallCount);
        probe.Partial(1, "one two three four five six seven");
        probe.Clock.Advance(700);
        Assert.Equal("one two three four five six seven", (await probe.Started()).SourceText);
        Assert.False((await probe.Next()).IsFinal);
    }

    [Theory]
    [InlineData("ja", "今日", "今日は", "今日は晴れ", "今日は晴れだ")]
    [InlineData("zh", "你好", "你好吗", "你好吗朋友", "你好吗朋友们")]
    public async Task Ideographic_partials_require_three_new_characters(
        string language, string two, string three, string five, string six)
    {
        await using var probe = new SchedulerProbe();
        probe.Partial(1, two, language);
        probe.Clock.Advance(700);
        Assert.Equal(0, probe.Clock.ActiveTimers);
        Assert.Equal(0, probe.Translator.CallCount);

        probe.Partial(1, three, language);
        probe.Clock.Advance(700);
        Assert.Equal(three, (await probe.Started()).SourceText);
        Assert.False((await probe.Next()).IsFinal);

        probe.Partial(1, five, language);
        probe.Clock.Advance(700);
        Assert.Equal(0, probe.Clock.ActiveTimers);
        Assert.Equal(1, probe.Translator.CallCount);

        probe.Partial(1, six, language);
        probe.Clock.Advance(700);
        Assert.Equal(six, (await probe.Started()).SourceText);
        Assert.False((await probe.Next()).IsFinal);
    }

    [Fact]
    public async Task New_partial_cancels_the_running_partial_and_final_cancels_the_replacement()
    {
        await using var probe = new SchedulerProbe(gate: (request, token) => request.IsPartial
            ? Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token)
            : Task.CompletedTask);
        probe.Partial(1, "one two three");
        probe.Clock.Advance(700);
        Assert.Equal("one two three", (await probe.Started()).SourceText);

        probe.Partial(1, "one two three four five six");
        probe.Clock.Advance(700);
        Assert.Equal("one two three four five six", (await probe.Started()).SourceText);
        Assert.True(Assert.Single(probe.Translator.Calls).WasCancelled);

        probe.Final(1, "final text");
        Assert.Equal("final text", (await probe.Started()).SourceText);
        Assert.True((await probe.Next()).IsFinal);
        Assert.Equal(2, probe.Translator.Calls.Count(call => call.WasCancelled));
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task New_segment_cancels_an_older_partial_even_before_three_words_are_committed()
    {
        CancellationToken partialToken = default;
        await using var probe = new SchedulerProbe(gate: (request, token) =>
        {
            if (!request.IsPartial)
            {
                return Task.CompletedTask;
            }

            partialToken = token;
            return Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        });
        probe.Partial(1, "one two three");
        probe.Clock.Advance(700);
        Assert.True((await probe.Started()).IsPartial);

        probe.Partial(2, "hello");
        Assert.True(partialToken.IsCancellationRequested);

        probe.Final(2, "next final");
        var notice = await probe.Next();
        Assert.Equal(2, notice.Id);
        Assert.True(notice.IsFinal);
        Assert.True(probe.Translator.Calls[0].WasCancelled);
        Assert.False(probe.HasNotice);
    }

    [Fact]
    public async Task Slow_local_provider_skips_partials_until_measured_throughput_recovers()
    {
        var slow = SchedulerProbe.Gate();
        var fast = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(partials: false, gate: (request, token) => request.SourceText switch
        {
            "slow final" => slow.Task.WaitAsync(token),
            "fast final" => fast.Task.WaitAsync(token),
            _ => Task.CompletedTask,
        });
        probe.Translator.WhenSource("slow final", new string('a', 40));
        probe.Translator.WhenSource("fast final", new string('b', 400));

        probe.Final(1, "slow final");
        await probe.Started();
        probe.Clock.Advance(2_000);
        slow.SetResult();
        await probe.Next();

        probe.Partial(2, "one two three");
        probe.Clock.Advance(700);
        Assert.Equal(0, probe.Clock.ActiveTimers);
        Assert.Equal(1, probe.Translator.CallCount);

        probe.Final(2, "fast final");
        Assert.Equal("fast final", (await probe.Started()).SourceText);
        probe.Clock.Advance(100);
        fast.SetResult();
        await probe.Next();

        probe.Partial(3, "four five six");
        probe.Clock.Advance(700);
        var request = await probe.Started();
        Assert.True(request.IsPartial);
        Assert.Equal(new[] { "slow final", "fast final" }, request.ContextFinals);
        Assert.False((await probe.Next()).IsFinal);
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
        probe.Final(3, "check other slot");
        Assert.Equal("check other slot", (await probe.Started()).SourceText);
        Assert.Equal(3, (await probe.Next()).Id);
        hold.SetResult();

        var first = await probe.Next();
        var duplicate = await probe.Next();
        Assert.Equal(1, first.Id);
        Assert.Equal(2, duplicate.Id);
        Assert.Equal(first.Text, duplicate.Text);
        probe.Final(4, "same words");
        Assert.Equal(first.Text, (await probe.Next()).Text);
        Assert.Equal(2, probe.Translator.CallCount);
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
    public async Task Remote_finals_use_the_free_slot_past_newer_queued_duplicates()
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
        Assert.Equal("independent final", (await probe.Started()).SourceText);
        Assert.Equal(3, (await probe.Next()).Id);
        releaseDuplicate.SetResult();

        Assert.Equal(1, (await probe.Next()).Id);
        Assert.Equal(5, (await probe.Next()).Id);
        Assert.Equal(4, (await probe.Next()).Id);
        Assert.Equal(3, probe.Translator.CallCount);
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
    [InlineData(TranslatorKind.Remote, 8, 2)]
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
        for (int id = 1; id <= 24; id++)
        {
            probe.Final(id, $"caption {id}");
        }

        for (int index = 0; index < expected; index++)
        {
            await probe.Started();
        }

        // A gate signals just before returning to the fake. A scheduler event
        // cannot complete while all provider calls are held.
        Assert.False(probe.HasNotice);
        release.SetResult();
        for (int index = 0; index < 24; index++)
        {
            Assert.True((await probe.Next()).IsFinal);
        }

        Assert.Equal(expected, peak);
    }

    [Theory]
    [InlineData(128, 1)]
    [InlineData(130, 3)]
    public async Task Overflow_drops_pending_partial_before_the_oldest_final(int lastId, int firstRetained)
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, token) =>
            request.SourceText == "held" ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Final(0, "held");
        await probe.Started();

        probe.Partial(130, "a superseded partial");
        probe.Partial(131, "the newest partial");
        for (int id = 1; id <= lastId; id++)
        {
            probe.Final(id, $"caption {id}");
        }

        probe.Clock.Advance(700);
        hold.SetResult();
        Assert.Equal(0, (await probe.Next()).Id);

        for (int id = lastId; id >= firstRetained; id--)
        {
            var notice = await probe.Next();
            Assert.Equal(id, notice.Id);
            Assert.True(notice.IsFinal);
        }

        await SchedulerProbe.Within(probe.Scheduler.StopAsync());
        Assert.Equal(129, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);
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
    public async Task Cancelled_hung_partial_is_abandoned_at_deadline_and_unblocks_next_partial(TranslatorKind kind)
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
        probe.Clock.Advance(700);
        Assert.Equal("one two three", (await probe.Started()).SourceText);

        probe.Clock.Advance(500);
        probe.Partial(2, "four five six");
        probe.Clock.Advance(700);
        await SchedulerProbe.Within(probe.Clock.WaitForTimerDueAsync(TimeSpan.FromMilliseconds(800)));
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);

        probe.Clock.Advance(799);
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);

        int timerChangesBeforeDeadline = probe.Clock.TimerChanges;
        probe.Clock.Advance(1);
        if (kind == TranslatorKind.Local)
        {
            // Wait until Dispatch expires and abandons the hung partial (disarming the deadline timer).
            await SchedulerProbe.Within(probe.Clock.WaitForTimerChangeAsync(timerChangesBeforeDeadline));
            // The abandoned partial still occupies the single local slot; the next partial waits for its return.
            Assert.Equal(0, probe.Clock.ActiveTimers);
            Assert.Equal(1, probe.Translator.CallCount);
            Assert.False(probe.HasNotice);
            hungPartial.SetResult();
        }

        Assert.Equal("four five six", (await probe.Started()).SourceText);
        var notice = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] four five six", false, null), notice);
        Assert.False(probe.HasNotice);
        Assert.Equal(0, probe.Clock.ActiveTimers);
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

            // Finals queued behind the active call are kept, then refused (never dropped) once it is abandoned.
            probe.Final(id + 1, $"queued {round}");
            probe.Final(id + 2, $"queued again {round}");
            probe.Clock.Advance(1_000);
            Assert.Equal(new SchedulerProbe.Notice(id, null, true, TranslationUnavailableReason.Timeout),
                await probe.Next());
            Assert.Equal(new SchedulerProbe.Notice(id + 2, null, true, TranslationUnavailableReason.Stalled),
                await probe.Next());
            Assert.Equal(new SchedulerProbe.Notice(id + 1, null, true, TranslationUnavailableReason.Stalled),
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
    [InlineData(TranslatorKind.Local, true)]
    [InlineData(TranslatorKind.Local, false)]
    [InlineData(TranslatorKind.Remote, true)]
    [InlineData(TranslatorKind.Remote, false)]
    public async Task Late_final_cancels_in_flight_higher_segment_partial_and_publishes_final_before_partial(
        TranslatorKind kind, bool honourToken)
    {
        var holdPartial = SchedulerProbe.Gate();
        int partialCalls = 0;
        CancellationToken partialToken = default;
        await using var probe = new SchedulerProbe(kind, gate: (request, token) =>
        {
            if (!request.IsPartial || Interlocked.Increment(ref partialCalls) > 1)
            {
                return Task.CompletedTask;
            }

            partialToken = token;
            return honourToken ? holdPartial.Task.WaitAsync(token) : holdPartial.Task;
        });

        probe.Partial(2, "partial two words");
        probe.Clock.Advance(700);
        Assert.Equal("partial two words", (await probe.Started()).SourceText);

        probe.Final(1, "late final one");
        Assert.True(partialToken.IsCancellationRequested);
        if (!honourToken)
        {
            holdPartial.SetResult();
        }

        var firstNotice = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] late final one", true, null), firstNotice);
        Assert.False(probe.HasNotice);

        probe.Partial(2, "partial two words");
        probe.Clock.Advance(700);
        var secondNotice = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] partial two words", false, null), secondNotice);
    }

    [Fact]
    public async Task Late_final_clears_queued_higher_segment_partial()
    {
        await using var probe = new SchedulerProbe();
        probe.Partial(2, "one two three");
        probe.Final(1, "late final one");

        var notice = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] late final one", true, null), notice);

        probe.Clock.Advance(1_000);
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.False(probe.HasNotice);
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

    [Fact]
    public async Task Advancing_segment_while_cancelled_partial_unwinds_still_delivers_queued_final()
    {
        var holdPartial = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (request, _) =>
            request.IsPartial ? holdPartial.Task : Task.CompletedTask);

        probe.Partial(1, "one two three");
        probe.Clock.Advance(700);
        Assert.True((await probe.Started()).IsPartial);

        probe.Final(1, "final one");
        probe.Partial(2, "hi");
        holdPartial.SetResult();

        var notice = await probe.Next();
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] final one", true, null), notice);
        Assert.False(probe.HasNotice);
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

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
