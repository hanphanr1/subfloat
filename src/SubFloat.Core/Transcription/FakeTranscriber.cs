namespace SubFloat.Core.Transcription;

/// <summary>A scripted result and decoder latency, with an optional failure after that latency.</summary>
public sealed record FakeTranscription(TranscriptionResult Result, TimeSpan Delay, Exception? Error = null);

/// <summary>One decode call. Timestamps use the fake transcriber's time provider.</summary>
public sealed record FakeTranscriptionCall(
    int SampleCount, TranscriptionOptions Options, long StartTimestamp, long? EndTimestamp = null);

/// <summary>A sample-count-driven transcriber for tests and offline fixtures.</summary>
public sealed class FakeTranscriber : ITranscriber
{
    private readonly Lock gate = new();
    private readonly TimeProvider timeProvider;
    private readonly Func<int, FakeTranscription> script;
    private readonly List<FakeTranscriptionCall> calls = new();
    private int concurrentCalls;
    private int maxConcurrentCalls;

    public FakeTranscriber(TimeProvider timeProvider, Func<int, FakeTranscription> script)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(script);
        this.timeProvider = timeProvider;
        this.script = script;
    }

    public IReadOnlyList<FakeTranscriptionCall> Calls
    {
        get
        {
            lock (gate)
            {
                return calls.ToArray();
            }
        }
    }

    public int MaxConcurrentCalls
    {
        get
        {
            lock (gate)
            {
                return maxConcurrentCalls;
            }
        }
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
    {
        int index;
        lock (gate)
        {
            index = calls.Count;
            calls.Add(new(samples.Length, options, timeProvider.GetTimestamp()));
            maxConcurrentCalls = Math.Max(maxConcurrentCalls, ++concurrentCalls);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = script(samples.Length);
            ArgumentOutOfRangeException.ThrowIfLessThan(step.Delay, TimeSpan.Zero);
            if (step.Delay > TimeSpan.Zero)
            {
                var due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var timer = timeProvider.CreateTimer(_ => due.TrySetResult(), null, step.Delay, Timeout.InfiniteTimeSpan);
                await due.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (step.Error is { } error)
            {
                throw error;
            }

            return step.Result;
        }
        finally
        {
            lock (gate)
            {
                calls[index] = calls[index] with { EndTimestamp = timeProvider.GetTimestamp() };
                concurrentCalls--;
            }
        }
    }
}
