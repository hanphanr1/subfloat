using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// What a pipeline run needs from its recognition engine: VAD input, caption events and counters. Implemented by the
/// growing-window <see cref="CaptionEngine"/> (through <see cref="WindowedCaptionEngine"/>) and by
/// <see cref="StreamingCaptionEngine"/>.
/// </summary>
/// <remarks>
/// The pipeline feeds VAD events from one processing loop, in source order, and disposes the engine only after that
/// loop has ended. Events may be raised on the feeding thread or on an engine worker; subscribers must not block.
/// </remarks>
internal interface ICaptionRunEngine : IAsyncDisposable
{
    event Action<PartialUpdatedEvent>? PartialUpdated;

    event Action<FinalizedEvent>? Finalized;

    event Action<CaptionEngineStateChange>? StateChanged;

    long DroppedFinalCount { get; }

    CaptionDecodeStats DecodeStats { get; }

    void Start();

    void Feed(SpeechStartedEvent value);

    void Feed(SpeechChunkEvent value);

    void Feed(SpeechEndedEvent value);
}

/// <summary>Adapts the growing-window <see cref="CaptionEngine"/> without adding work to its hot path.</summary>
internal sealed class WindowedCaptionEngine(CaptionEngine inner) : ICaptionRunEngine
{
    private readonly CaptionEngine inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public event Action<PartialUpdatedEvent>? PartialUpdated
    {
        add => inner.PartialUpdated += value;
        remove => inner.PartialUpdated -= value;
    }

    public event Action<FinalizedEvent>? Finalized
    {
        add => inner.Finalized += value;
        remove => inner.Finalized -= value;
    }

    public event Action<CaptionEngineStateChange>? StateChanged
    {
        add => inner.StateChanged += value;
        remove => inner.StateChanged -= value;
    }

    public long DroppedFinalCount => inner.DroppedFinalCount;

    public CaptionDecodeStats DecodeStats => inner.DecodeStats;

    public void Start() => inner.Start();

    public void Feed(SpeechStartedEvent value) => inner.Feed(value);

    public void Feed(SpeechChunkEvent value) => inner.Feed(value);

    public void Feed(SpeechEndedEvent value) => inner.Feed(value);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
