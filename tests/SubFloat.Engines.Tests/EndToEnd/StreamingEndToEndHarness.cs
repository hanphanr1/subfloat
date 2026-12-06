using System.Diagnostics;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.History;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;
using SubFloat.Engines.Tests.Support;

namespace SubFloat.Engines.Tests.EndToEnd;

internal sealed record StreamingRunResult(
    TimeSpan? FirstPartialElapsedFromStart,
    IReadOnlyList<HistoryEntry> Finals,
    CaptionPipelineMetrics Metrics,
    IReadOnlyList<CaptionPipelineState> States,
    int TranscribeCallCount,
    TimeSpan TotalDecodeTime,
    TimeSpan WallDuration);

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory(string prefix = "subfloat-e2e-")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(string fileName) => System.IO.Path.Combine(Path, fileName);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class MeteringTranscriber : ITranscriber
{
    private readonly ITranscriber _inner;
    private readonly TimeProvider _timeProvider;
    private int _callCount;
    private int _inFlight;
    private long _totalDecodeTicks;
    private long _lastActivityStamp;

    public MeteringTranscriber(ITranscriber inner, TimeProvider timeProvider)
    {
        _inner = inner;
        _timeProvider = timeProvider;
        _lastActivityStamp = timeProvider.GetTimestamp();
    }

    public int CallCount => Volatile.Read(ref _callCount);

    public int InFlight => Volatile.Read(ref _inFlight);

    public TimeSpan TotalDecodeTime => TimeSpan.FromTicks(Interlocked.Read(ref _totalDecodeTicks));

    public long LastActivityStamp => Interlocked.Read(ref _lastActivityStamp);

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
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivityStamp, _timeProvider.GetTimestamp());
}

internal static class LongSpeechFixtureBuilder
{
    private const int LeadingSilenceMs = 240;
    private const int TrailingSilenceMs = 300;
    private const int InterUtteranceGapMs = 120;
    private const int SilencePadMs = 20;
    private const float SpeechRmsThreshold = 0.01f;

    public static (string WavPath, TimeSpan Duration, IReadOnlyList<string> SourceIds, string SourceText) WriteLongEnglishSpeechWav(
        string destinationPath,
        TimeSpan? minimumDuration = null)
    {
        TimeSpan targetDuration = minimumDuration ?? TimeSpan.FromSeconds(35);
        SpeechFixtureManifest manifest = SpeechFixtureLoader.LoadManifest();
        List<SpeechFixtureEntry> utterances = manifest.Fixtures
            .Where(static f => string.Equals(f.Language, "en", StringComparison.Ordinal)
                && string.Equals(f.Role, "utterance", StringComparison.Ordinal))
            .ToList();

        if (utterances.Count == 0)
        {
            throw new InvalidOperationException("No English utterance fixtures found in scripts.json.");
        }

        var trimmed = new (SpeechFixtureEntry Entry, float[] Samples, int Start, int Length)[utterances.Count];
        for (int i = 0; i < utterances.Count; i++)
        {
            float[] raw = SpeechFixtureLoader.ReadSamples(utterances[i].File);
            (int start, int length) = TrimSilenceRange(raw);
            if (length <= 0)
            {
                throw new InvalidDataException($"Fixture '{utterances[i].File}' contains no audible speech.");
            }

            trimmed[i] = (utterances[i], raw, start, length);
        }

        int sampleRate = AudioFormat.CaptionSampleRate;
        int targetSamples = checked((int)Math.Ceiling(targetDuration.TotalSeconds * sampleRate));
        int leadSamples = LeadingSilenceMs * sampleRate / 1000;
        int trailSamples = TrailingSilenceMs * sampleRate / 1000;
        int gapSamples = InterUtteranceGapMs * sampleRate / 1000;

        var picks = new List<int>();
        int totalSamples = leadSamples + trailSamples;
        int index = 0;
        while (totalSamples < targetSamples)
        {
            if (picks.Count > 0)
            {
                totalSamples = checked(totalSamples + gapSamples);
            }

            int pick = index % trimmed.Length;
            picks.Add(pick);
            totalSamples = checked(totalSamples + trimmed[pick].Length);
            index++;
        }

        var combined = new float[totalSamples];
        int writePos = leadSamples;
        var sourceIds = new string[picks.Count];
        var sourceTexts = new string[picks.Count];
        for (int i = 0; i < picks.Count; i++)
        {
            if (i > 0)
            {
                writePos += gapSamples;
            }

            (SpeechFixtureEntry entry, float[] samples, int start, int length) = trimmed[picks[i]];
            samples.AsSpan(start, length).CopyTo(combined.AsSpan(writePos, length));
            writePos += length;
            sourceIds[i] = entry.Id;
            sourceTexts[i] = entry.Text;
        }

        using (FileStream stream = File.Create(destinationPath))
        {
            WavWriter.Write(stream, AudioFormat.Caption, WavEncoding.Pcm16, combined);
        }

        TimeSpan actualDuration = TimeSpan.FromSeconds((double)combined.Length / sampleRate);
        return (destinationPath, actualDuration, sourceIds, string.Join(' ', sourceTexts));
    }

    private static (int Start, int Length) TrimSilenceRange(ReadOnlySpan<float> samples)
    {
        int frameSize = AudioFormat.CaptionFrameSize;
        int firstSpeech = -1;
        int lastSpeechEnd = -1;

        for (int offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
        {
            if (SpeechFixtureLoader.ComputeRms(samples.Slice(offset, frameSize)) >= SpeechRmsThreshold)
            {
                if (firstSpeech < 0)
                {
                    firstSpeech = offset;
                }

                lastSpeechEnd = offset + frameSize;
            }
        }

        if (firstSpeech < 0)
        {
            return (0, 0);
        }

        int padSamples = SilencePadMs * AudioFormat.CaptionSampleRate / 1000;
        int start = Math.Max(0, firstSpeech - padSamples);
        int end = Math.Min(samples.Length, lastSpeechEnd + padSamples);
        return (start, end - start);
    }
}

internal static class StreamingPipelineRunner
{
    private static readonly TimeSpan DrainQuietWindow = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DrainPollStep = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan DrainMaxWait = TimeSpan.FromSeconds(20);

    public static async Task<StreamingRunResult> RunWavAsync(
        string wavPath,
        ITranscriber transcriber,
        string? sourceLanguage,
        double speed,
        CancellationToken cancellationToken,
        int vadEndSilenceMs = 500,
        int cellsPerLine = 42)
    {
        TimeProvider timeProvider = TimeProvider.System;
        using var historyDir = new TempDirectory("subfloat-e2e-hist-");
        var history = new HistoryStore(historyDir.Path, timeProvider, enabled: true);
        var metered = new MeteringTranscriber(transcriber, timeProvider);
        var options = new CaptionPipelineOptions
        {
            Mode = CaptionMode.Source,
            CellsPerLine = cellsPerLine,
            SourceLanguage = sourceLanguage,
            TargetLanguage = "vi",
            VadEndSilenceMs = vadEndSilenceMs,
            Translator = null,
        };

        await using var source = new FileAudioSource(wavPath, timeProvider, speed);
        await using var pipeline = new CaptionPipeline(metered, timeProvider, options, history: history);

        var statesLock = new Lock();
        var states = new List<CaptionPipelineState>();
        var sourceEndedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long firstPartialTicks = -1;
        long lastActivityStamp = timeProvider.GetTimestamp();
        long startStamp = 0;

        pipeline.StateChanged += state =>
        {
            Interlocked.Exchange(ref lastActivityStamp, timeProvider.GetTimestamp());
            lock (statesLock)
            {
                states.Add(state);
            }

            if (state.Status is CaptionPipelineStatus.SourceEnded or CaptionPipelineStatus.Error)
            {
                sourceEndedTcs.TrySetResult();
            }
        };

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long now = timeProvider.GetTimestamp();
            Interlocked.Exchange(ref lastActivityStamp, now);
            if (Volatile.Read(ref firstPartialTicks) < 0 && HasSourceText(snapshot))
            {
                TimeSpan elapsed = timeProvider.GetElapsedTime(startStamp, now);
                Interlocked.CompareExchange(ref firstPartialTicks, elapsed.Ticks, -1);
            }
        };

        startStamp = timeProvider.GetTimestamp();
        await pipeline.StartAsync(source, title: Path.GetFileNameWithoutExtension(wavPath)).ConfigureAwait(false);

        await sourceEndedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        await DrainAfterSourceEndedAsync(
            pipeline,
            metered,
            timeProvider,
            () => Interlocked.Read(ref lastActivityStamp),
            cancellationToken).ConfigureAwait(false);

        CaptionPipelineMetrics metrics = pipeline.GetMetrics();
        TimeSpan wallDuration = timeProvider.GetElapsedTime(startStamp);

        await pipeline.StopAsync().ConfigureAwait(false);
        await pipeline.WhenProviderCallsDrained().WaitAsync(cancellationToken).ConfigureAwait(false);

        var finals = new List<HistoryEntry>();
        foreach (HistorySession session in history.ListSessions())
        {
            finals.AddRange(history.ReadEntries(session.Id));
        }

        IReadOnlyList<CaptionPipelineState> recordedStates;
        lock (statesLock)
        {
            recordedStates = states.ToArray();
        }

        long capturedFirstPartialTicks = Volatile.Read(ref firstPartialTicks);
        TimeSpan? firstPartial = capturedFirstPartialTicks >= 0
            ? TimeSpan.FromTicks(capturedFirstPartialTicks)
            : null;

        return new StreamingRunResult(
            FirstPartialElapsedFromStart: firstPartial,
            Finals: finals,
            Metrics: metrics,
            States: recordedStates,
            TranscribeCallCount: metered.CallCount,
            TotalDecodeTime: metered.TotalDecodeTime,
            WallDuration: wallDuration);
    }

    private static bool HasSourceText(CaptionPresentationSnapshot snapshot)
    {
        for (int i = 0; i < snapshot.SourceLines.Length; i++)
        {
            if (!snapshot.SourceLines[i].IsEmpty)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task DrainAfterSourceEndedAsync(
        CaptionPipeline pipeline,
        MeteringTranscriber metered,
        TimeProvider timeProvider,
        Func<long> getLastPipelineActivity,
        CancellationToken cancellationToken)
    {
        long drainStarted = timeProvider.GetTimestamp();
        long quietStart = 0;
        long previousActivity = 0;
        long previousFinals = -1;

        while (timeProvider.GetElapsedTime(drainStarted) < DrainMaxWait)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await pipeline.WhenProviderCallsDrained().WaitAsync(cancellationToken).ConfigureAwait(false);

            long activity = Math.Max(getLastPipelineActivity(), metered.LastActivityStamp);
            long finalsCount = pipeline.GetMetrics().Latency.OnsetToFinal.TotalSampleCount;
            bool busy = metered.InFlight > 0;

            if (busy || activity != previousActivity || finalsCount != previousFinals)
            {
                previousActivity = activity;
                previousFinals = finalsCount;
                quietStart = timeProvider.GetTimestamp();
            }
            else if (timeProvider.GetElapsedTime(quietStart) >= DrainQuietWindow)
            {
                return;
            }

            await Task.Delay(DrainPollStep, cancellationToken).ConfigureAwait(false);
        }
    }
}
