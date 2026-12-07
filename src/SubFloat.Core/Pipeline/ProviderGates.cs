using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Pipeline;

/// <summary>Counts provider calls that have started and not yet returned, across every run of a pipeline.</summary>
internal sealed class ProviderCalls
{
    private readonly Lock gate = new();
    private int outstanding;
    private TaskCompletionSource? drained;

    public void Enter()
    {
        lock (gate)
        {
            outstanding++;
        }
    }

    public void Exit()
    {
        TaskCompletionSource? done = null;
        lock (gate)
        {
            if (--outstanding == 0)
            {
                done = drained;
                drained = null;
            }
        }

        done?.TrySetResult();
    }

    public Task WhenDrained()
    {
        lock (gate)
        {
            return outstanding == 0
                ? Task.CompletedTask
                : (drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }
}

/// <summary>
/// Serialises decodes from every engine a pipeline creates. Stopping a run never waits for a decode that ignores its
/// token; that decode keeps the transcriber, and the next run's decodes wait here (cancellably) instead of running
/// beside it. At most one call into the transcriber is ever outstanding.
/// </summary>
internal sealed class SerialTranscriber(ITranscriber inner, ProviderCalls calls) : ITranscriber
{
    private readonly SemaphoreSlim slot = new(1, 1);

    public async Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
    {
        await slot.WaitAsync(cancellationToken).ConfigureAwait(false);
        calls.Enter();
        try
        {
            return await inner.TranscribeAsync(samples, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            calls.Exit();
            slot.Release();
        }
    }
}

/// <summary>
/// Caps calls into one translator at the scheduler's slot count (two for a remote translator with concurrency of at
/// least two, otherwise one) across every scheduler a pipeline creates, so calls abandoned by stopped runs cannot
/// accumulate beyond that.
/// </summary>
internal sealed class GatedTranslator : IStreamingTranslator
{
    private readonly ITranslator inner;
    private readonly ProviderCalls calls;
    private readonly SemaphoreSlim slots;

    public GatedTranslator(ITranslator inner, ProviderCalls calls)
    {
        this.inner = inner;
        this.calls = calls;
        var capabilities = inner.Capabilities;
        int count = capabilities.Kind == TranslatorKind.Remote && capabilities.MaxConcurrency >= 2 ? 2 : 1;
        slots = new SemaphoreSlim(count, count);
    }

    public TranslatorCapabilities Capabilities => inner.Capabilities;

    public bool SupportsStreaming => inner is IStreamingTranslator { SupportsStreaming: true };

    public async ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
    {
        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        calls.Enter();
        try
        {
            return await inner.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            calls.Exit();
            slots.Release();
        }
    }

    public async ValueTask<TranslationResult> TranslateStreamingAsync(
        TranslationRequest request,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken = default)
    {
        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        calls.Enter();
        try
        {
            return inner is IStreamingTranslator { SupportsStreaming: true } streaming
                ? await streaming.TranslateStreamingAsync(request, onDelta, cancellationToken).ConfigureAwait(false)
                : await inner.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            calls.Exit();
            slots.Release();
        }
    }
}
