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

    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, Func<TranslationRequest, TranslationResult>> _sourceRules = new(StringComparer.Ordinal);
    private readonly Queue<Func<TranslationRequest, TranslationResult>> _queuedOutcomes = new();
    private readonly Queue<FakeTranslatorCall> _calls = new();

    private TimeSpan _delay;
    private Func<TranslationRequest, CancellationToken, Task>? _delayGate;
    private int _callSequence;

    public FakeTranslator(
        TranslatorCapabilities? capabilities = null,
        TimeProvider? timeProvider = null,
        int maxRecordedCalls = DefaultMaxRecordedCalls)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecordedCalls, 1);
        MaxRecordedCalls = maxRecordedCalls;
        Capabilities = capabilities ?? new TranslatorCapabilities(TranslatorKind.Local, canAffordPartials: true, maxConcurrency: 1);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int MaxRecordedCalls { get; }
    public TranslatorCapabilities Capabilities { get; }

    public int CallCount { get { lock (_gate) { return _callSequence; } } }
    public IReadOnlyList<FakeTranslatorCall> Calls { get { lock (_gate) { return _calls.ToArray(); } } }

    public FakeTranslator WhenSource(string sourceText, string translation)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        return WhenSource(sourceText, TranslationResult.Succeeded(translation));
    }

    public FakeTranslator WhenSource(string sourceText, TranslationResult result)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate) { _sourceRules[sourceText] = _ => result; }
        return this;
    }

    public FakeTranslator WhenSource(string sourceText, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentNullException.ThrowIfNull(exception);
        lock (_gate) { _sourceRules[sourceText] = _ => throw exception; }
        return this;
    }

    public FakeTranslator EnqueueResult(TranslationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate) { _queuedOutcomes.Enqueue(_ => result); }
        return this;
    }

    public FakeTranslator EnqueueException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_gate) { _queuedOutcomes.Enqueue(_ => throw exception); }
        return this;
    }

    public FakeTranslator SetDelay(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        lock (_gate) { _delay = delay; }
        return this;
    }

    public FakeTranslator SetDelayGate(Func<TranslationRequest, CancellationToken, Task>? delayGate)
    {
        lock (_gate) { _delayGate = delayGate; }
        return this;
    }

    public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        int sequence;
        TimeSpan delay;
        Func<TranslationRequest, CancellationToken, Task>? delayGate;
        lock (_gate)
        {
            sequence = ++_callSequence;
            delay = _delay;
            delayGate = _delayGate;
        }

        DateTimeOffset timestamp = _timeProvider.GetUtcNow();
        if (delay == TimeSpan.Zero && delayGate is null)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                RecordCall(sequence, request, timestamp, TranslationStatus.Cancelled, wasCancelled: true);
                return ValueTask.FromCanceled<TranslationResult>(cancellationToken);
            }

            return ValueTask.FromResult(EvaluateScriptedOutcome(sequence, request, timestamp));
        }

        return ExecuteAsynchronously(sequence, request, timestamp, delay, delayGate, cancellationToken);
    }

    private async ValueTask<TranslationResult> ExecuteAsynchronously(
        int sequence,
        TranslationRequest request,
        DateTimeOffset timestamp,
        TimeSpan delay,
        Func<TranslationRequest, CancellationToken, Task>? delayGate,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            if (delayGate is not null)
            {
                await delayGate(request, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            RecordCall(sequence, request, timestamp, TranslationStatus.Cancelled, wasCancelled: true);
            throw;
        }
        catch
        {
            RecordCall(sequence, request, timestamp, TranslationStatus.Unavailable, wasCancelled: false);
            throw;
        }

        return EvaluateScriptedOutcome(sequence, request, timestamp);
    }

    private TranslationResult EvaluateScriptedOutcome(int sequence, TranslationRequest request, DateTimeOffset timestamp)
    {
        Func<TranslationRequest, TranslationResult>? resolver = null;
        lock (_gate)
        {
            if (_sourceRules.TryGetValue(request.SourceText, out Func<TranslationRequest, TranslationResult>? rule))
            {
                resolver = rule;
            }
            else if (_queuedOutcomes.Count > 0)
            {
                resolver = _queuedOutcomes.Dequeue();
            }
        }

        try
        {
            TranslationResult result = resolver is not null
                ? resolver(request)
                : IsSameLanguage(request)
                    ? TranslationResult.Skipped("Source and target languages are identical.")
                    : TranslationResult.Succeeded($"[{request.TargetLanguage}] {request.SourceText}");

            RecordCall(sequence, request, timestamp, result.Status, wasCancelled: false);
            return result;
        }
        catch (OperationCanceledException)
        {
            RecordCall(sequence, request, timestamp, TranslationStatus.Cancelled, wasCancelled: true);
            throw;
        }
        catch
        {
            RecordCall(sequence, request, timestamp, TranslationStatus.Unavailable, wasCancelled: false);
            throw;
        }
    }

    private static bool IsSameLanguage(TranslationRequest request)
    {
        string source = request.SourceLanguage.Trim();
        string target = request.TargetLanguage.Trim();
        return !string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase)
            && string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
    }

    private void RecordCall(
        int sequence,
        TranslationRequest request,
        DateTimeOffset timestamp,
        TranslationStatus status,
        bool wasCancelled)
    {
        lock (_gate)
        {
            if (_calls.Count >= MaxRecordedCalls)
            {
                _calls.Dequeue();
            }

            _calls.Enqueue(new FakeTranslatorCall(sequence, request, timestamp, status, wasCancelled));
        }
    }
}
