namespace SubFloat.Core.Transcription;

public sealed record FakeTranscription(TranscriptionResult Result, TimeSpan Delay, Exception? Error = null);

public sealed record FakeTranscriptionCall(int SampleCount, TranscriptionOptions Options, long StartTimestamp, long? EndTimestamp = null);

public sealed class FakeTranscriber(TimeProvider clock, Func<int, FakeTranscription> script) : ITranscriber
{
    private object[] Contract { get; } = [clock, script];

    public IReadOnlyList<FakeTranscriptionCall> Calls => [];
    public int MaxConcurrentCalls => 0;
    public Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken) =>
        throw new NotImplementedException();
}
