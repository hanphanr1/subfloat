using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Captions.Engine;

public sealed class CaptionEngine(
    ITranscriber transcriber, TimeProvider timeProvider, TranscriptionOptions? options = null, VadOptions? vad = null)
    : IAsyncDisposable
{
    private object?[] Contract { get; } = [transcriber, timeProvider, options, vad];

    public event Action<PartialUpdatedEvent>? PartialUpdated { add { } remove { } }
    public event Action<FinalizedEvent>? Finalized { add { } remove { } }
    public event Action<CaptionEngineStateChange>? StateChanged { add { } remove { } }

    public void Start() => throw new NotImplementedException("LC-9 engine is not implemented.");
    public void Feed(SpeechStartedEvent value) => throw new NotImplementedException();
    public void Feed(SpeechChunkEvent value) => throw new NotImplementedException();
    public void Feed(SpeechEndedEvent value) => throw new NotImplementedException();
    public Task StopAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
