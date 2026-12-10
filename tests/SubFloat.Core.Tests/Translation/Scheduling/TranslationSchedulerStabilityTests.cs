using System.Threading.Channels;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

public sealed class TranslationSchedulerStabilityTests
{
    [Fact]
    public async Task Randomised_concurrent_ingress_and_provider_failures_account_for_dropped_finals_and_serialise_events()
    {
        const int count = 112;
        var random = new Random(62813);
        var jobs = Enumerable.Range(1, count)
            .Select(id => new Job(id, random.Next(1, 6), random.Next(7) == 0))
            .ToArray();
        random.Shuffle(jobs.AsSpan());
        var scripts = jobs.ToDictionary(job => job.Source);
        int inFlight = 0;
        int providerOverlaps = 0;
        int publishing = 0;
        int eventOverlaps = 0;
        var ingress = SchedulerProbe.Gate();
        var providerClock = new FakeProviderClock();

        await using var probe = new SchedulerProbe(TranslatorKind.Remote, partials: false, gate: async (request, token) =>
        {
            if (Interlocked.Increment(ref inFlight) > 2)
            {
                Interlocked.Increment(ref providerOverlaps);
            }

            try
            {
                if (scripts.TryGetValue(request.SourceText, out var job))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(job.Delay), providerClock, token);
                    if (job.Fail)
                    {
                        throw new InvalidOperationException("scripted provider failure");
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });
        probe.Scheduler.TranslationUpdated += _ => ObserveEvent();
        probe.Scheduler.TranslationUnavailable += _ => ObserveEvent();

        void ObserveEvent()
        {
            if (Interlocked.Increment(ref publishing) > 1)
            {
                Interlocked.Increment(ref eventOverlaps);
            }

            Thread.Yield();
            Interlocked.Decrement(ref publishing);
        }

        var producers = jobs.Chunk(28).Select(chunk => Task.Run(async () =>
        {
            await ingress.Task;
            foreach (var job in chunk)
            {
                Thread.Yield();
                probe.Final(job.Id, job.Source);
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        ingress.SetResult();
        var finished = new HashSet<int>();
        var failures = new HashSet<int>();
        TimeSpan maxBackoff = TimeSpan.FromSeconds(2);
        Task<SchedulerProbe.Notice>? nextNotice = null;
        Task<bool>? timerSignal = null;
        Task? schedulerTimerSignal = null;
        while (finished.Count + probe.Scheduler.GetMetrics().DroppedStaleChunks < count)
        {
            nextNotice ??= probe.Next();
            if (!nextNotice.IsCompleted)
            {
                if (providerClock.ActiveTimers > 0)
                {
                    await Task.Yield();
                    providerClock.Advance(1);
                    probe.Clock.Advance(1);
                    continue;
                }

                if (probe.Clock.CurrentDue is { } due && due <= maxBackoff)
                {
                    await Task.Yield();
                    probe.Clock.Advance((int)Math.Ceiling(due.TotalMilliseconds));
                    continue;
                }

                timerSignal ??= providerClock.WaitForTimerAsync();
                schedulerTimerSignal ??= probe.Clock.WaitForTimerAtMostAsync(maxBackoff);
                await SchedulerProbe.Within(Task.WhenAny(nextNotice, timerSignal, schedulerTimerSignal));
                if (timerSignal.IsCompleted)
                {
                    providerClock.DrainSignal();
                    timerSignal = null;
                }

                if (schedulerTimerSignal.IsCompleted)
                {
                    schedulerTimerSignal = null;
                }

                if (!nextNotice.IsCompleted)
                {
                    continue;
                }
            }

            var notice = await nextNotice;
            nextNotice = null;
            if (notice.IsFinal)
            {
                Assert.True(finished.Add(notice.Id), $"Duplicate final outcome for segment {notice.Id}");
                if (notice.Reason.HasValue)
                {
                    failures.Add(notice.Id);
                }
            }
            else
            {
                Assert.DoesNotContain(notice.Id, finished);
            }

            Assert.InRange(probe.Clock.ActiveTimers, 0, 1);
            if (providerClock.ActiveTimers == 0 && probe.Clock.CurrentDue is { } pendingDue && pendingDue <= maxBackoff)
            {
                probe.Clock.Advance((int)Math.Ceiling(pendingDue.TotalMilliseconds));
            }
        }

        await SchedulerProbe.Within(Task.WhenAll(producers));
        await SchedulerProbe.Within(probe.Scheduler.StopAsync());
        Assert.Equal(count, finished.Count + probe.Scheduler.GetMetrics().DroppedStaleChunks);
        Assert.Equal(jobs.Where(job => job.Fail && finished.Contains(job.Id)).Select(job => job.Id).Order(), failures.Order());
        Assert.Equal(0, Volatile.Read(ref providerOverlaps));
        Assert.Equal(0, Volatile.Read(ref eventOverlaps));
        Assert.Equal(0, probe.Clock.ActiveTimers);
        Assert.Equal(0, providerClock.ActiveTimers);
        Assert.False(probe.HasNotice);
    }

    [Theory]
    [InlineData(TranslatorKind.Local, 1, 4711)]
    [InlineData(TranslatorKind.Local, 1, 90210)]
    [InlineData(TranslatorKind.Remote, 2, 4711)]
    [InlineData(TranslatorKind.Remote, 2, 90210)]
    public async Task Randomised_token_ignoring_slow_provider_never_exceeds_concurrency_and_accounts_for_stale_finals(
        TranslatorKind kind, int concurrency, int seed)
    {
        const int count = 40;
        const int deadlineMs = 1_000;
        var random = new Random(seed);
        var delays = new Dictionary<string, int>();
        for (int id = 1; id <= count + 1; id++)
        {
            delays[$"final {id}"] = RandomDelay();
            delays[$"partial words for {id}"] = RandomDelay();
        }

        int inFlight = 0;
        int peak = 0;
        var providerClock = new FakeProviderClock();
        await using var probe = new SchedulerProbe(kind, gate: async (request, _) =>
        {
            int current = Interlocked.Increment(ref inFlight);
            int observed = Volatile.Read(ref peak);
            while (current > observed && Interlocked.CompareExchange(ref peak, current, observed) != observed)
            {
                observed = Volatile.Read(ref peak);
            }

            try
            {
                // Ignores its token: a timed-out call keeps running until its scripted delay passes.
                await Task.Delay(TimeSpan.FromMilliseconds(delays[request.SourceText]), providerClock);
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }, requestDeadline: TimeSpan.FromMilliseconds(deadlineMs));

        var outcomes = new Dictionary<int, SchedulerProbe.Notice>();
        int submitted = 0;
        int steps = 0;
        Task<SchedulerProbe.Notice>? nextNotice = null;
        Task<bool>? timerSignal = null;
        Task? schedulerTimerSignal = null;
        while (outcomes.Count + probe.Scheduler.GetMetrics().DroppedStaleChunks < count)
        {
            Assert.True(++steps < 20_000, $"No progress: {outcomes.Count}/{count} finals resolved.");
            if (submitted < count && random.Next(8) == 0)
            {
                submitted++;
                probe.Final(submitted, $"final {submitted}");
            }

            nextNotice ??= probe.Next();
            while (nextNotice.IsCompleted)
            {
                var notice = await nextNotice;
                nextNotice = null;
                if (notice.IsFinal)
                {
                    Assert.True(outcomes.TryAdd(notice.Id, notice), $"Duplicate final outcome for segment {notice.Id}");
                    Assert.True(notice.Text is not null || notice.Reason is TranslationUnavailableReason.Timeout
                        or TranslationUnavailableReason.Stalled, $"Unexpected outcome {notice}");
                }
                else
                {
                    Assert.DoesNotContain(notice.Id, outcomes.Keys);
                }

                if (outcomes.Count + probe.Scheduler.GetMetrics().DroppedStaleChunks == count)
                {
                    break;
                }

                nextNotice = probe.Next();
            }

            Assert.InRange(Volatile.Read(ref peak), 0, concurrency);
            if (outcomes.Count + probe.Scheduler.GetMetrics().DroppedStaleChunks == count)
            {
                break;
            }

            if (submitted > outcomes.Count + probe.Scheduler.GetMetrics().DroppedStaleChunks && providerClock.ActiveTimers == 0 && probe.Clock.CurrentDue is null)
            {
                timerSignal ??= providerClock.WaitForTimerAsync();
                schedulerTimerSignal ??= probe.Clock.WaitForTimerAtMostAsync(TimeSpan.MaxValue);
                await SchedulerProbe.Within(Task.WhenAny(nextNotice!, timerSignal, schedulerTimerSignal));
                if (timerSignal.IsCompleted)
                {
                    providerClock.DrainSignal();
                    timerSignal = null;
                }

                if (schedulerTimerSignal.IsCompleted)
                {
                    schedulerTimerSignal = null;
                }

                continue;
            }

            await Task.Yield();
            int step = random.Next(1, 120);
            providerClock.Advance(step);
            probe.Clock.Advance(step);
        }

        await SchedulerProbe.Within(probe.Scheduler.StopAsync());
        while (probe.HasNotice)
        {
            var trailing = await probe.Next();
            Assert.False(trailing.IsFinal, $"Duplicate final outcome for segment {trailing.Id}");
            Assert.DoesNotContain(trailing.Id, outcomes.Keys);
        }

        Task drained = probe.Scheduler.WhenProviderCallsDrained();
        for (int i = 0; i < 2_000 && !drained.IsCompleted && providerClock.ActiveTimers > 0; i++)
        {
            await Task.Yield();
            providerClock.Advance(100);
        }

        await SchedulerProbe.Within(drained);
        Assert.Equal(count, outcomes.Count + probe.Scheduler.GetMetrics().DroppedStaleChunks);
        Assert.InRange(Volatile.Read(ref peak), 1, concurrency);
        Assert.Contains(outcomes.Values, notice => notice.Text is not null);
        Assert.Contains(outcomes.Values, notice => notice.Reason == TranslationUnavailableReason.Timeout);
        Assert.Equal(0, probe.Clock.ActiveTimers);
        Assert.Equal(0, providerClock.ActiveTimers);
        Assert.False(probe.HasNotice);

        int RandomDelay() => random.Next(20) switch
        {
            < 14 => random.Next(20, 800),
            < 19 => random.Next(deadlineMs - 100, deadlineMs + 600),
            _ => 5 * deadlineMs,
        };
    }

    [Fact]
    public async Task Two_hours_of_unique_finals_keep_the_cache_bounded_and_leave_timers_idle()
    {
        const int count = 2 * 60 * 60 / 5;
        await using var probe = new SchedulerProbe();
        for (int id = 1; id <= count; id++)
        {
            probe.Clock.Advance(5_000);
            probe.Final(id, $"caption {id}");
            Assert.Equal(id, (await probe.Next()).Id);
        }

        int oldestRetained = count - TranslationCache.DefaultCapacity + 1;
        probe.Final(count + 1, $"caption {oldestRetained}");
        Assert.Equal(count + 1, (await probe.Next()).Id);
        Assert.Equal(count, probe.Translator.CallCount);

        probe.Final(count + 2, $"caption {oldestRetained - 1}");
        Assert.Equal(count + 2, (await probe.Next()).Id);
        Assert.Equal(count + 1, probe.Translator.CallCount);
        Assert.All(probe.Translator.Calls, call => Assert.InRange(call.Request.ContextFinals.Count, 0, 2));
        Assert.Equal(0, probe.Clock.ActiveTimers);
    }

    [Fact]
    public async Task Warm_prefix_ingress_while_a_local_prefix_runs_has_zero_managed_allocations()
    {
        var hold = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(gate: (_, token) => hold.Task.WaitAsync(token));
        probe.Partial(1, "one two three");
        await probe.Started();
        for (int i = 0; i < 1_024; i++)
        {
            SendPair();
        }

        Assert.True(SpinWait.SpinUntil(() => !probe.Scheduler.IsDispatching, TimeSpan.FromSeconds(5)));
        int timerChangesBefore = probe.Clock.TimerChanges;
        long minAllocated = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10_000; i++)
            {
                SendPair();
            }

            minAllocated = Math.Min(minAllocated, GC.GetAllocatedBytesForCurrentThread() - start);
        }

        // The running call is never cancelled and the newest prefix simply waits in the pending slot.
        Assert.Equal(0, minAllocated);
        Assert.Equal(timerChangesBefore, probe.Clock.TimerChanges);
        Assert.Equal(1, probe.Translator.CallCount);
        hold.SetResult();
        Assert.Equal(new SchedulerProbe.Notice(1, "[vi] one two three", false, null), await probe.Next());

        void SendPair()
        {
            probe.Partial(1, "one two three four");
            probe.Partial(1, "one two three five");
        }
    }

    [Fact]
    public async Task Warm_prefix_ingress_while_final_is_in_flight_has_zero_managed_allocations()
    {
        var holdFinal = SchedulerProbe.Gate();
        await using var probe = new SchedulerProbe(TranslatorKind.Remote, concurrency: 1, gate: (request, token) =>
            request.IsPartial ? Task.CompletedTask : holdFinal.Task.WaitAsync(token));

        probe.Final(1, "held final");
        await probe.Started();

        for (int i = 0; i < 1_024; i++)
        {
            SendPair();
        }

        Assert.True(SpinWait.SpinUntil(() => !probe.Scheduler.IsDispatching, TimeSpan.FromSeconds(5)));
        int timerChangesBefore = probe.Clock.TimerChanges;
        long minAllocated = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10_000; i++)
            {
                SendPair();
            }

            minAllocated = Math.Min(minAllocated, GC.GetAllocatedBytesForCurrentThread() - start);
        }

        Assert.Equal(0, minAllocated);
        Assert.Equal(timerChangesBefore, probe.Clock.TimerChanges);
        Assert.Equal(1, probe.Clock.ActiveTimers);
        Assert.Equal(1, probe.Translator.CallCount);
        holdFinal.SetResult();
        Assert.Equal(1, (await probe.Next()).Id);
        Assert.Equal(new SchedulerProbe.Notice(2, "[vi] one two four", false, null), await probe.Next());

        void SendPair()
        {
            probe.Partial(2, "one two three");
            probe.Partial(2, "one two four");
        }
    }

    private readonly record struct Job(int Id, int Delay, bool Fail)
    {
        public string Source => $"final {Id}";
    }

    private sealed class FakeProviderClock : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private readonly Channel<byte> _signals = Channel.CreateBounded<byte>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        public int ActiveTimers => _clock.ActiveTimers;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        public override long GetTimestamp() => GetUtcNow().UtcTicks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = new SignallingTimer(_clock.CreateTimer(callback, state, dueTime, period), _signals.Writer);
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                _signals.Writer.TryWrite(0);
            }

            return timer;
        }

        public void Advance(int milliseconds) => _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));

        public Task<bool> WaitForTimerAsync() => _signals.Reader.WaitToReadAsync().AsTask();

        public void DrainSignal() => _signals.Reader.TryRead(out _);

        private sealed class SignallingTimer(ITimer timer, ChannelWriter<byte> signals) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                bool changed = timer.Change(dueTime, period);
                if (changed && dueTime != Timeout.InfiniteTimeSpan)
                {
                    signals.TryWrite(0);
                }

                return changed;
            }

            public void Dispose() => timer.Dispose();

            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }
}
