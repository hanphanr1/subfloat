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
        probe.Partial(2, "one two three");
        probe.Clock.Advance(700);
        Assert.Equal(0, probe.Clock.ActiveTimers);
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
        Assert.Equal(0, probe.Clock.ActiveTimers);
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
        await SchedulerProbe.Within(probe.Clock.TimerArmed);
        probe.Clock.Advance(399);
        Assert.Equal(3, probe.Translator.CallCount);
        probe.Clock.Advance(1);
        Assert.Equal("one two three", (await probe.Started()).SourceText);
        var delayedPartial = await probe.Next();
        Assert.Equal(5, delayedPartial.Id);
        Assert.False(delayedPartial.IsFinal);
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
        Assert.Equal(new SchedulerProbe.Notice(1, null, false, TranslationUnavailableReason.ProviderError), failure);
        probe.Partial(2, "one two three");
        probe.Clock.Advance(4_000);
        Assert.Equal(1, probe.Translator.CallCount);
        Assert.Equal(0, probe.Clock.ActiveTimers);

        probe.Translator.EnqueueResult(TranslationResult.Unavailable("untrusted provider details"));
        probe.Final(2, "fails again");
        Assert.Equal(TranslationUnavailableReason.ProviderError, (await probe.Next()).Reason);
        probe.Final(3, "recovers");
        await SchedulerProbe.Within(probe.Clock.TimerArmed);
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
    public async Task In_flight_partial_success_does_not_clear_a_concurrent_provider_failure()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, gate: (request, token) =>
            request.IsPartial ? hold.Task.WaitAsync(token) : Task.CompletedTask);
        probe.Translator.WhenSource("fails", new InvalidOperationException("provider down"));

        probe.Partial(10, "one two three");
        probe.Clock.Advance(700);
        Assert.True((await probe.Started()).IsPartial);
        probe.Final(9, "fails");
        Assert.Equal(TranslationUnavailableReason.ProviderError, (await probe.Next()).Reason);
        hold.SetResult();
        Assert.False((await probe.Next()).IsFinal);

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
        probe.Final(1, "translate me");
        Assert.Equal(new SchedulerProbe.Notice(1, null, false, TranslationUnavailableReason.InvalidOutput),
            await probe.Next());

        probe.Final(2, "translate me");
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] translate me", true, null), await probe.Next());
        Assert.Equal(2, probe.Translator.CallCount);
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

        Assert.Contains(probe.Translator.Calls, call => call.WasCancelled && call.Request.SourceText == "held");
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

    private static void WaitSynchronously(Task task) => task.GetAwaiter().GetResult();
}
