using System.Threading.Channels;
using SubFloat.Core.Transcription;

namespace SubFloat.Core.Tests.Captions.Engine;

internal sealed class GatedTranscriber : ITranscriber, IDisposable
{
    private readonly Channel<Request> requests = Channel.CreateUnbounded<Request>();
    private readonly CancellationTokenSource cleanup = new();
    private int activeCalls;
    private int callCount;
    private int overlap;

    public int CallCount => Volatile.Read(ref callCount);
    public bool Overlapped => Volatile.Read(ref overlap) > 0;

    public Task<Request> NextAsync() => EngineTimeProvider.ReadAsync(requests.Reader);

    public async Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref activeCalls) > 1)
        {
            Volatile.Write(ref overlap, 1);
        }

        Interlocked.Increment(ref callCount);
        var request = new Request(samples, options, cancellationToken);
        using var registration = cancellationToken.Register(() => request.Cancelled.TrySetResult());
        requests.Writer.TryWrite(request);
        try
        {
            // A test can hold a decode after cancellation until it explicitly lets the decoder exit.
            return await request.Result.Task.WaitAsync(cleanup.Token);
        }
        finally
        {
            Interlocked.Decrement(ref activeCalls);
        }
    }

    public void ReleaseAll() => cleanup.Cancel();
    public void Dispose() => cleanup.Dispose();

    internal sealed class Request(ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
    {
        public ReadOnlyMemory<float> Samples { get; } = samples;
        public TranscriptionOptions Options { get; } = options;
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TranscriptionResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(string text, string? language = "vi") => Result.SetResult(new(text, language));
        public void Fail(Exception error) => Result.SetException(error);
        public void AcknowledgeCancellation() => Result.SetCanceled(cancellationToken);
    }
}
