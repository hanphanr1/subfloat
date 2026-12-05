namespace SubFloat.Core.Translation.Primitives;

/// <summary>Recorded invocation on <see cref="FakeTranslator"/>.</summary>
public sealed record FakeTranslatorCall(
    int SequenceNumber,
    TranslationRequest Request,
    DateTimeOffset TimestampUtc,
    TranslationStatus OutcomeStatus,
    bool WasCancelled);

/// <summary>
/// Deterministic, scriptable <see cref="ITranslator"/> test double with call recording,
/// injected <see cref="TimeProvider"/> delay, and injectable async delay gate.
/// Retains at most <see cref="MaxRecordedCalls"/> call records to keep memory bounded in stress tests.
/// </summary>
public sealed class FakeTranslator : ITranslator
{
    public const int DefaultMaxRecordedCalls = 10_000;

    public FakeTranslator(
        TranslatorCapabilities? capabilities = null,
        TimeProvider? timeProvider = null,
        int maxRecordedCalls = DefaultMaxRecordedCalls)
    {
        if (maxRecordedCalls < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRecordedCalls), maxRecordedCalls, "Must be at least 1.");
        }

        MaxRecordedCalls = maxRecordedCalls;
        _ = capabilities;
        _ = timeProvider;
    }

    public int MaxRecordedCalls { get; }

    public TranslatorCapabilities Capabilities => throw new NotImplementedException();

    public int CallCount => throw new NotImplementedException();

    public IReadOnlyList<FakeTranslatorCall> Calls => throw new NotImplementedException();

    public FakeTranslator WhenSource(string sourceText, string translation) => throw new NotImplementedException();

    public FakeTranslator WhenSource(string sourceText, TranslationResult result) => throw new NotImplementedException();

    public FakeTranslator WhenSource(string sourceText, Exception exception) => throw new NotImplementedException();

    public FakeTranslator EnqueueResult(TranslationResult result) => throw new NotImplementedException();

    public FakeTranslator EnqueueException(Exception exception) => throw new NotImplementedException();

    public FakeTranslator SetHandler(Func<TranslationRequest, CancellationToken, ValueTask<TranslationResult>>? handler) => throw new NotImplementedException();

    public FakeTranslator SetDefaultFactory(Func<TranslationRequest, TranslationResult>? factory) => throw new NotImplementedException();

    public FakeTranslator SetDelay(TimeSpan delay) => throw new NotImplementedException();

    public FakeTranslator SetDelayGate(Func<TranslationRequest, CancellationToken, Task>? delayGate) => throw new NotImplementedException();

    public FakeTranslator UpdateCapabilities(TranslatorCapabilities capabilities) => throw new NotImplementedException();

    public void ResetCalls() => throw new NotImplementedException();

    public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();
}
