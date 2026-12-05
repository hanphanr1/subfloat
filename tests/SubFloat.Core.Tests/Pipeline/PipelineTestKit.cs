using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

/// <summary>Manual clock with a monotonic timestamp; timers only fire inside <see cref="Advance"/>.</summary>
internal sealed class PipelineClock : TimeProvider
{
    private readonly ManualTimeProvider clock = new();
    private readonly long origin;

    public PipelineClock() => origin = clock.GetUtcNow().Ticks;

    public int ActiveTimers => clock.ActiveTimers;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    public override long GetTimestamp() => clock.GetUtcNow().Ticks - origin;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        clock.CreateTimer(callback, state, dueTime, period);

    public void Advance(TimeSpan duration) => clock.Advance(duration);

    public void AdvanceMs(int milliseconds) => clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
}

/// <summary>Test-driven source: the test pushes blocks; each enumeration continues where the last stopped.</summary>
internal sealed class FakeAudioSource(AudioFormat? format = null) : IAudioSource
{
    private static readonly object EndMarker = new();
    private readonly Channel<object> items = Channel.CreateUnbounded<object>();
    private long position;
    private int active;
    private int enumerations;

    public AudioFormat Format { get; } = format ?? AudioFormat.Caption;

    public int ActiveEnumerations => Volatile.Read(ref active);

    public int Enumerations => Volatile.Read(ref enumerations);

    public void Push(float[] interleaved) => items.Writer.TryWrite(interleaved);

    public void Fail(Exception error) => items.Writer.TryWrite(error);

    public void End() => items.Writer.TryWrite(EndMarker);

    public async IAsyncEnumerable<AudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref active);
        Interlocked.Increment(ref enumerations);
        try
        {
            while (true)
            {
                object item = await items.Reader.ReadAsync(cancellationToken);
                if (item is float[] samples)
                {
                    var frame = new AudioFrame(Format, samples, position);
                    position += frame.FrameCount;
                    yield return frame;
                }
                else if (item is Exception error)
                {
                    throw error;
                }
                else
                {
                    yield break;
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Returns text chosen by the snapshot's peak level so tests can tell utterances and sources apart.</summary>
internal sealed class ScriptedTranscriber : ITranscriber
{
    public const string QuietText = "alpha one two three";
    public const string LoudText = "bravo four five six";

    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int calls;
    private volatile bool hang;
    private volatile Exception? failure;

    public int Calls => Volatile.Read(ref calls);

    /// <summary>While set, a call ignores its token and waits for <see cref="Release"/>.</summary>
    public bool Hang
    {
        get => hang;
        set => hang = value;
    }

    public Exception? Failure
    {
        get => failure;
        set => failure = value;
    }

    /// <summary>Completes when a hanging call has started.</summary>
    public Task Entered => entered.Task;

    public void Release() => release.TrySetResult();

    public async Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref calls);
        float peak = 0;
        foreach (float sample in samples.Span)
        {
            peak = Math.Max(peak, Math.Abs(sample));
        }

        if (hang)
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (failure is { } error)
        {
            throw error;
        }

        return new TranscriptionResult(peak >= 0.5f ? LoudText : QuietText, "en");
    }
}

/// <summary>Signals: tones well above the VAD threshold and digital silence.</summary>
internal static class Speech
{
    public const float Quiet = 0.3f;
    public const float Loud = 0.6f;

    public static float[] Tone(int milliseconds, float amplitude = Quiet, int sampleRate = AudioFormat.CaptionSampleRate, int channels = 1)
    {
        int frames = sampleRate * milliseconds / 1000;
        float[] samples = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            float value = amplitude * (float)Math.Sin(Math.Tau * 440 * i / sampleRate);
            for (int channel = 0; channel < channels; channel++)
            {
                samples[i * channels + channel] = value;
            }
        }

        return samples;
    }

    public static float[] Silence(int milliseconds, int sampleRate = AudioFormat.CaptionSampleRate, int channels = 1) =>
        new float[sampleRate * milliseconds / 1000 * channels];

    /// <summary>One complete segment: speech then enough silence for the 500 ms endpoint.</summary>
    public static void Utterance(FakeAudioSource source, float amplitude = Quiet)
    {
        source.Push(Tone(1_000, amplitude));
        source.Push(Silence(600));
    }
}

/// <summary>Bounded waits for conditions that no event announces.</summary>
internal static class Wait
{
    public static void Until(Func<bool> condition, string because) =>
        Assert.True(SpinWait.SpinUntil(condition, PipelineProbe.Timeout), because);
}

/// <summary>Hand-built WAVE files, including headers no writer would produce.</summary>
internal static class WavBytes
{
    /// <summary>A canonical 44-byte PCM16 header followed by <paramref name="dataBytes"/> zero bytes.</summary>
    public static byte[] Pcm16(int sampleRate, int channels, int dataBytes = 0)
    {
        int blockSize = channels * 2;
        byte[] bytes = new byte[44 + dataBytes];
        var span = bytes.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)(36 + dataBytes));
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..], (uint)((long)sampleRate * blockSize));
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..], (ushort)blockSize);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..], (uint)dataBytes);
        return bytes;
    }
}

/// <summary>Records presenter snapshots and pipeline states and lets tests await a matching one.</summary>
internal sealed class PipelineProbe : IDisposable
{
    /// <summary>Safety cap only: every wait normally completes as soon as the awaited event is published.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly Lock gate = new();
    private readonly CaptionPipeline pipeline;
    private readonly List<CaptionPresentationSnapshot> snapshots = [];
    private readonly List<CaptionPipelineState> states = [];
    private readonly List<Waiter> waiters = [];

    public PipelineProbe(CaptionPipeline pipeline)
    {
        this.pipeline = pipeline;
        pipeline.Presenter.SnapshotChanged += OnSnapshot;
        pipeline.StateChanged += OnState;
    }

    public IReadOnlyList<CaptionPresentationSnapshot> Snapshots
    {
        get
        {
            lock (gate)
            {
                return snapshots.ToArray();
            }
        }
    }

    public IReadOnlyList<CaptionPipelineState> States
    {
        get
        {
            lock (gate)
            {
                return states.ToArray();
            }
        }
    }

    public int SnapshotCount
    {
        get
        {
            lock (gate)
            {
                return snapshots.Count;
            }
        }
    }

    public int StateCount
    {
        get
        {
            lock (gate)
            {
                return states.Count;
            }
        }
    }

    public static string SourceText(CaptionPresentationSnapshot snapshot) => Join(snapshot.SourceLines);

    public static string TranslationText(CaptionPresentationSnapshot snapshot) => Join(snapshot.TranslationLines);

    /// <summary>Matches a snapshot showing exactly <paramref name="text"/> as committed source text.</summary>
    public static Func<CaptionPresentationSnapshot, bool> IsFinal(string text) => snapshot =>
        SourceText(snapshot) == text && snapshot.SourceLines.All(line => line.TailSpan.IsEmpty);

    /// <summary>Returns the first snapshot at or after index <paramref name="from"/> that matches, waiting if needed.</summary>
    public Task<CaptionPresentationSnapshot> SnapshotAsync(Func<CaptionPresentationSnapshot, bool> match, int from = 0) =>
        WaitAsync(() => snapshots.Skip(from).FirstOrDefault(match), match, null);

    /// <summary>Returns the first state at or after index <paramref name="from"/> that matches, waiting if needed.</summary>
    public Task<CaptionPipelineState> StateAsync(Func<CaptionPipelineState, bool> match, int from = 0) =>
        WaitAsync(() => states.Skip(from).FirstOrDefault(match), null, match);

    public Task<CaptionPresentationSnapshot> SourceAsync(string text, int from = 0) =>
        SnapshotAsync(snapshot => SourceText(snapshot).Contains(text, StringComparison.Ordinal), from);

    public Task<CaptionPresentationSnapshot> TranslationAsync(string text, int from = 0) =>
        SnapshotAsync(snapshot => TranslationText(snapshot).Contains(text, StringComparison.Ordinal), from);

    public Task<CaptionPipelineState> StatusAsync(CaptionPipelineStatus status, int from = 0) =>
        StateAsync(state => state.Status == status, from);

    public void Dispose()
    {
        pipeline.Presenter.SnapshotChanged -= OnSnapshot;
        pipeline.StateChanged -= OnState;
    }

    private async Task<T> WaitAsync<T>(Func<T?> existing, Func<CaptionPresentationSnapshot, bool>? snapshot,
        Func<CaptionPipelineState, bool>? state) where T : class
    {
        var waiter = new Waiter(snapshot, state);
        lock (gate)
        {
            if (existing() is { } found)
            {
                return found;
            }

            waiters.Add(waiter);
        }

        object result = await waiter.Completion.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        return (T)result;
    }

    private void OnSnapshot(object? sender, CaptionPresentationSnapshot snapshot) => Record(snapshots, snapshot);

    private void OnState(CaptionPipelineState state) => Record(states, state);

    private void Record<T>(List<T> list, T item) where T : class
    {
        List<Waiter> matched = [];
        lock (gate)
        {
            list.Add(item);
            foreach (var waiter in waiters)
            {
                if (waiter.Matches(item))
                {
                    matched.Add(waiter);
                }
            }

            waiters.RemoveAll(matched.Contains);
        }

        foreach (var waiter in matched)
        {
            waiter.Completion.TrySetResult(item);
        }
    }

    private static string Join(ImmutableArray<CaptionLine> lines) =>
        string.Join(" | ", lines.Where(line => !line.IsEmpty).Select(line => line.Text));

    private sealed class Waiter(Func<CaptionPresentationSnapshot, bool>? snapshot, Func<CaptionPipelineState, bool>? state)
    {
        public TaskCompletionSource<object> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Matches(object item) => item switch
        {
            CaptionPresentationSnapshot value => snapshot?.Invoke(value) == true,
            CaptionPipelineState value => state?.Invoke(value) == true,
            _ => false,
        };
    }
}

/// <summary>Counts every HTTP request that would leave the process and answers it locally.</summary>
internal sealed class RecordingHandler : HttpMessageHandler
{
    private int requests;

    public int Requests => Volatile.Read(ref requests);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref requests);
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("remote translation"),
        });
    }
}

/// <summary>A remote translator stand-in that talks HTTP through an injected handler.</summary>
internal sealed class HttpTranslator(HttpMessageHandler handler) : ITranslator, IDisposable
{
    private readonly HttpClient client = new(handler, disposeHandler: false);

    public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Remote, canAffordPartials: false, maxConcurrency: 1);

    public async ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await client.PostAsync(
            new Uri("http://127.0.0.1:9/chat/completions"), new StringContent("{}"), cancellationToken);
        return TranslationResult.Succeeded(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    public void Dispose() => client.Dispose();
}

/// <summary>Passes writes through after showing each block to a hook, which may throw to inject a fault.</summary>
internal sealed class HookStream(Stream inner, Action<byte[]> onWrite) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }

    public override void Flush()
    {
        onWrite([]);
        inner.Flush();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        onWrite(buffer.ToArray());
        inner.Write(buffer);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
