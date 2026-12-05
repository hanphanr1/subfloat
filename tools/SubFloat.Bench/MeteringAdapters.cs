using SubFloat.Core.Audio;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Bench;

internal sealed class BenchMeteringTranscriber : ITranscriber
{
    private const int MaxRecordedDecodes = 2_048;

    private readonly ITranscriber _inner;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<double> _perDecodeRtfs = new(64);

    private int _callCount;
    private int _inFlight;
    private long _totalDecodeTicks;
    private long _lastActivityStamp;

    public BenchMeteringTranscriber(ITranscriber inner, TimeProvider timeProvider)
    {
        _inner = inner;
        _timeProvider = timeProvider;
        _lastActivityStamp = timeProvider.GetTimestamp();
    }

    public int CallCount => Volatile.Read(ref _callCount);

    public int InFlight => Volatile.Read(ref _inFlight);

    public TimeSpan TotalDecodeTime => TimeSpan.FromTicks(Interlocked.Read(ref _totalDecodeTicks));

    public long LastActivityStamp => Interlocked.Read(ref _lastActivityStamp);

    public void ResetFixture()
    {
        lock (_gate)
        {
            _perDecodeRtfs.Clear();
            Volatile.Write(ref _callCount, 0);
            Interlocked.Exchange(ref _totalDecodeTicks, 0);
            Interlocked.Exchange(ref _lastActivityStamp, _timeProvider.GetTimestamp());
        }
    }

    public double[] SnapshotPerDecodeRtfs()
    {
        lock (_gate)
        {
            return [.. _perDecodeRtfs];
        }
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples,
        TranscriptionOptions options,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _callCount);
        Interlocked.Increment(ref _inFlight);
        Touch();
        long start = _timeProvider.GetTimestamp();
        try
        {
            return await _inner.TranscribeAsync(samples, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TimeSpan elapsed = _timeProvider.GetElapsedTime(start);
            Interlocked.Add(ref _totalDecodeTicks, elapsed.Ticks);
            if (samples.Length > 0)
            {
                double audioSeconds = (double)samples.Length / AudioFormat.CaptionSampleRate;
                double rtf = elapsed.TotalSeconds / audioSeconds;
                lock (_gate)
                {
                    if (_perDecodeRtfs.Count < MaxRecordedDecodes)
                    {
                        _perDecodeRtfs.Add(rtf);
                    }
                }
            }

            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivityStamp, _timeProvider.GetTimestamp());
}

internal sealed class BenchMeteringTranslator : ITranslator
{
    private const int MaxRecordedCalls = 2_048;

    private readonly ITranslator _inner;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<double> _callLatenciesMs = new(64);

    private int _callCount;
    private int _successCount;
    private int _inFlight;
    private long _lastActivityStamp;

    public BenchMeteringTranslator(ITranslator inner, TimeProvider timeProvider)
    {
        _inner = inner;
        _timeProvider = timeProvider;
        _lastActivityStamp = timeProvider.GetTimestamp();
    }

    public TranslatorCapabilities Capabilities => _inner.Capabilities;

    public int CallCount => Volatile.Read(ref _callCount);

    public int SuccessCount => Volatile.Read(ref _successCount);

    public int InFlight => Volatile.Read(ref _inFlight);

    public long LastActivityStamp => Interlocked.Read(ref _lastActivityStamp);

    public void ResetFixture()
    {
        lock (_gate)
        {
            _callLatenciesMs.Clear();
            Volatile.Write(ref _callCount, 0);
            Volatile.Write(ref _successCount, 0);
            Interlocked.Exchange(ref _lastActivityStamp, _timeProvider.GetTimestamp());
        }
    }

    public double[] SnapshotCallLatenciesMs()
    {
        lock (_gate)
        {
            return [.. _callLatenciesMs];
        }
    }

    public async ValueTask<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _callCount);
        Interlocked.Increment(ref _inFlight);
        Touch();
        long start = _timeProvider.GetTimestamp();
        try
        {
            TranslationResult result = await _inner.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                Interlocked.Increment(ref _successCount);
                double ms = _timeProvider.GetElapsedTime(start).TotalMilliseconds;
                lock (_gate)
                {
                    if (_callLatenciesMs.Count < MaxRecordedCalls)
                    {
                        _callLatenciesMs.Add(ms);
                    }
                }
            }

            return result;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivityStamp, _timeProvider.GetTimestamp());
}
