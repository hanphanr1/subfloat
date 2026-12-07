using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Bench;

internal class BenchMeteringTranscriber : ITranscriber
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
        long start = Begin();
        try
        {
            return await _inner.TranscribeAsync(samples, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            End(start, samples.Length, counted: true);
        }
    }

    /// <summary>Marks a decode call as in flight and returns its start timestamp.</summary>
    protected long Begin()
    {
        Interlocked.Increment(ref _inFlight);
        Touch();
        return _timeProvider.GetTimestamp();
    }

    /// <summary>
    /// Ends a decode call: its time always counts in the totals; with <paramref name="counted"/> it is also a decode
    /// call whose real-time factor (time over <paramref name="samples"/> of audio) is recorded.
    /// </summary>
    protected void End(long start, long samples, bool counted)
    {
        TimeSpan elapsed = _timeProvider.GetElapsedTime(start);
        Interlocked.Add(ref _totalDecodeTicks, elapsed.Ticks);
        if (counted)
        {
            Interlocked.Increment(ref _callCount);
            if (samples > 0)
            {
                double audioSeconds = (double)samples / AudioFormat.CaptionSampleRate;
                double rtf = elapsed.TotalSeconds / audioSeconds;
                lock (_gate)
                {
                    if (_perDecodeRtfs.Count < MaxRecordedDecodes)
                    {
                        _perDecodeRtfs.Add(rtf);
                    }
                }
            }
        }

        Interlocked.Decrement(ref _inFlight);
        Touch();
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivityStamp, _timeProvider.GetTimestamp());
}

/// <summary>
/// Meters a streaming recognizer the way the pipeline drives it: every <see cref="IStreamingRecognizerSession.Accept"/>
/// and flush counts in the decode time; an accept that decoded a model chunk is a decode call whose real-time factor
/// covers the audio fed since the previous one. Exposes <see cref="IStreamingRecognizer"/> so the pipeline streams.
/// </summary>
internal sealed class BenchMeteringStreamingRecognizer(IStreamingRecognizer recognizer, ITranscriber inner, TimeProvider timeProvider)
    : BenchMeteringTranscriber(inner, timeProvider), IStreamingRecognizer
{
    public string Language => recognizer.Language;

    public IStreamingRecognizerSession CreateSession() => new Session(this, recognizer.CreateSession());

    private sealed class Session(BenchMeteringStreamingRecognizer owner, IStreamingRecognizerSession inner) : IStreamingRecognizerSession
    {
        private long pending;

        public bool Accept(ReadOnlySpan<float> samples)
        {
            pending += samples.Length;
            long start = owner.Begin();
            bool decoded = false;
            try
            {
                decoded = inner.Accept(samples);
                return decoded;
            }
            finally
            {
                owner.End(start, pending, counted: decoded);
                if (decoded)
                {
                    pending = 0;
                }
            }
        }

        public void Flush()
        {
            long start = owner.Begin();
            try
            {
                inner.Flush();
            }
            finally
            {
                owner.End(start, 0, counted: false);
            }
        }

        public string ReadText() => inner.ReadText();

        public void Reset()
        {
            pending = 0;
            inner.Reset();
        }

        public void Dispose() => inner.Dispose();
    }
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
