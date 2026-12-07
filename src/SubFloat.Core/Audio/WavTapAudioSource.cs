using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SubFloat.Core.Audio;

/// <summary>
/// Opt-in diagnostic <see cref="IAudioSource"/> decorator that tees the exact 16 kHz mono PCM16 audio
/// stream fed to ASR into a crash-safe RIFF/WAVE file while passing every <see cref="AudioFrame"/> through
/// untouched.
/// </summary>
/// <remarks>
/// <para>
/// Bounds: zero overhead when not constructed; lazily opens a single 16 KiB-buffered <see cref="FileStream"/>
/// on the first captured frame; reuses a single <c>byte[640]</c> PCM16 conversion buffer (zero per-frame
/// allocations on canonical 16 kHz mono frames); patches the RIFF/<c>data</c> sizes every 5 seconds and on
/// disposal so even an abrupt kill leaves a playable WAV; enforces a hard duration cap (default 10 minutes =
/// ~19.2 MB) and never throws filesystem errors into the live caption pipeline.
/// </para>
/// </remarks>
public sealed class WavTapAudioSource : IAudioSource
{
    public static readonly TimeSpan DefaultMaxDuration = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultHeaderFlushInterval = TimeSpan.FromSeconds(5);

    private const int WavHeaderBytes = 44;
    private const int FileBufferBytes = 16 * 1024;
    private const uint MaxRiffDataBytes = uint.MaxValue - (WavHeaderBytes - 8);

    private readonly IAudioSource inner;
    private readonly Action<string>? onWarning;
    private readonly long maxSamples;
    private readonly long headerFlushSamples;
    private readonly string capWarningMessage;
    private readonly Lock fileGate = new();

    private FileStream? stream;
    private byte[] pcmBuffer = new byte[AudioFormat.CaptionFrameSize * sizeof(short)];
    private AudioResampler? resampler;
    private float[] resampledScratch = [];
    private long writtenSamples;
    private long samplesSinceHeaderFlush;
    private bool stoppedWriting;
    private int capReached;
    private int disposed;

    public WavTapAudioSource(
        IAudioSource inner,
        string outputPath,
        TimeSpan? maxDuration = null,
        Action<string>? onWarning = null,
        TimeSpan? headerFlushInterval = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        TimeSpan effectiveMax = maxDuration ?? DefaultMaxDuration;
        if (effectiveMax <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDuration), maxDuration, "MaxDuration must be positive.");
        }

        long computedMaxSamples = (long)Math.Round(effectiveMax.TotalSeconds * AudioFormat.CaptionSampleRate);
        if (computedMaxSamples <= 0 || computedMaxSamples * sizeof(short) > MaxRiffDataBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDuration),
                maxDuration,
                "MaxDuration exceeds RIFF/WAVE PCM16 size limits.");
        }

        TimeSpan effectiveFlush = headerFlushInterval ?? DefaultHeaderFlushInterval;
        if (effectiveFlush <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(headerFlushInterval),
                headerFlushInterval,
                "HeaderFlushInterval must be positive.");
        }

        this.inner = inner;
        OutputPath = outputPath;
        this.onWarning = onWarning;
        maxSamples = computedMaxSamples;
        headerFlushSamples = Math.Max(1, (long)Math.Round(effectiveFlush.TotalSeconds * AudioFormat.CaptionSampleRate));
        capWarningMessage = effectiveMax == DefaultMaxDuration
            ? "ASR WAV dump reached 10 min cap and stopped."
            : $"ASR WAV dump reached {effectiveMax.TotalSeconds:0.#} s cap and stopped.";
    }

    public string OutputPath { get; }

    public long WrittenSamples => Interlocked.Read(ref writtenSamples);

    public bool CapReached => Volatile.Read(ref capReached) != 0;

    public async IAsyncEnumerable<AudioFrame> ReadFramesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        IAsyncEnumerator<AudioFrame> enumerator = inner.ReadFramesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                AudioFrame frame = enumerator.Current;
                TapFrame(frame);
                yield return frame;
            }
        }
        finally
        {
            CloseFile(flushResamplerTail: true);
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        CloseFile(flushResamplerTail: true);
        return inner.DisposeAsync();
    }

    private void TapFrame(AudioFrame frame)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        string? warning = null;
        lock (fileGate)
        {
            if (stoppedWriting)
            {
                return;
            }

            try
            {
                if (stream is null)
                {
                    OpenStreamLocked();
                }

                if (frame.Format == AudioFormat.Caption)
                {
                    if (resampler is not null)
                    {
                        FlushResamplerLocked(ref warning);
                        resampler = null;
                    }

                    if (!stoppedWriting)
                    {
                        WriteMonoSamplesLocked(frame.Samples.Span, ref warning);
                    }
                }
                else
                {
                    if (resampler is null || resampler.InputFormat != frame.Format)
                    {
                        if (resampler is not null)
                        {
                            FlushResamplerLocked(ref warning);
                        }

                        resampler = new AudioResampler(frame.Format);
                    }

                    if (!stoppedWriting)
                    {
                        int required = resampler.GetOutputCount(frame.FrameCount);
                        if (required > 0)
                        {
                            EnsureResampledScratch(required);
                            int produced = resampler.Process(frame.Samples.Span, resampledScratch);
                            if (produced > 0)
                            {
                                WriteMonoSamplesLocked(resampledScratch.AsSpan(0, produced), ref warning);
                            }
                        }
                        else
                        {
                            resampler.Process(frame.Samples.Span, Span<float>.Empty);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                stoppedWriting = true;
                CloseStreamLocked(patchHeader: true);
                warning = $"ASR WAV dump stopped after a write error ({ex.GetType().Name}); live captions continue normally.";
            }
        }

        if (warning is not null)
        {
            EmitWarning(warning);
        }
    }

    private void OpenStreamLocked()
    {
        string? directory = Path.GetDirectoryName(OutputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var opened = new FileStream(
            OutputPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            FileBufferBytes,
            FileOptions.None);
        try
        {
            Span<byte> header = stackalloc byte[WavHeaderBytes];
            BuildPcm16MonoHeader(header, dataBytes: 0);
            opened.Write(header);
            opened.Flush(flushToDisk: false);
            stream = opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    private void FlushResamplerLocked(ref string? warning)
    {
        if (resampler is null || stoppedWriting)
        {
            return;
        }

        int pending = resampler.PendingOutputCount;
        if (pending <= 0)
        {
            return;
        }

        EnsureResampledScratch(pending);
        int produced = resampler.Flush(resampledScratch);
        if (produced > 0)
        {
            WriteMonoSamplesLocked(resampledScratch.AsSpan(0, produced), ref warning);
        }
    }

    private void WriteMonoSamplesLocked(ReadOnlySpan<float> samples, ref string? warning)
    {
        if (samples.IsEmpty || stoppedWriting || stream is null)
        {
            return;
        }

        long currentWritten = Interlocked.Read(ref writtenSamples);
        long remaining = maxSamples - currentWritten;
        if (remaining <= 0)
        {
            FinishAtCapLocked(ref warning);
            return;
        }

        int toWrite = (int)Math.Min(samples.Length, remaining);
        int byteCount = toWrite * sizeof(short);
        if (pcmBuffer.Length < byteCount)
        {
            pcmBuffer = new byte[byteCount];
        }

        Span<byte> dest = pcmBuffer.AsSpan(0, byteCount);
        for (int i = 0; i < toWrite; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(dest.Slice(i * sizeof(short), sizeof(short)), Pcm16.FromFloat(samples[i]));
        }

        stream.Write(dest);
        currentWritten += toWrite;
        Interlocked.Exchange(ref writtenSamples, currentWritten);
        samplesSinceHeaderFlush += toWrite;

        if (currentWritten >= maxSamples)
        {
            FinishAtCapLocked(ref warning);
            return;
        }

        if (samplesSinceHeaderFlush >= headerFlushSamples)
        {
            PatchHeaderAndFlushLocked(currentWritten);
            samplesSinceHeaderFlush = 0;
        }
    }

    private void FinishAtCapLocked(ref string? warning)
    {
        stoppedWriting = true;
        Volatile.Write(ref capReached, 1);
        resampler = null;
        CloseStreamLocked(patchHeader: true);
        warning = capWarningMessage;
    }

    private void CloseFile(bool flushResamplerTail)
    {
        string? warning = null;
        lock (fileGate)
        {
            try
            {
                if (flushResamplerTail && !stoppedWriting && stream is not null && resampler is not null)
                {
                    FlushResamplerLocked(ref warning);
                    resampler = null;
                }
            }
            catch
            {
                // Teardown errors must never escape during disposal or end-of-stream cleanup.
            }

            stoppedWriting = true;
            resampler = null;
            CloseStreamLocked(patchHeader: true);
        }

        if (warning is not null)
        {
            EmitWarning(warning);
        }
    }

    private void CloseStreamLocked(bool patchHeader)
    {
        FileStream? active = stream;
        stream = null;
        if (active is null)
        {
            return;
        }

        try
        {
            if (patchHeader)
            {
                PatchHeaderOnStream(active, Interlocked.Read(ref writtenSamples));
                active.Flush(flushToDisk: false);
            }
        }
        catch
        {
            // Disposal must always release the OS file handle.
        }
        finally
        {
            active.Dispose();
        }
    }

    private void PatchHeaderAndFlushLocked(long totalSamples)
    {
        if (stream is null)
        {
            return;
        }

        PatchHeaderOnStream(stream, totalSamples);
        stream.Flush(flushToDisk: false);
    }

    private static void PatchHeaderOnStream(FileStream active, long totalSamples)
    {
        uint dataBytes = checked((uint)(totalSamples * sizeof(short)));
        uint riffSize = checked((uint)(WavHeaderBytes - 8) + dataBytes);
        Span<byte> sizeBytes = stackalloc byte[sizeof(uint)];

        BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, riffSize);
        active.Seek(4, SeekOrigin.Begin);
        active.Write(sizeBytes);

        BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, dataBytes);
        active.Seek(40, SeekOrigin.Begin);
        active.Write(sizeBytes);

        active.Seek(WavHeaderBytes + (long)dataBytes, SeekOrigin.Begin);
    }

    private static void BuildPcm16MonoHeader(Span<byte> header, uint dataBytes)
    {
        const ushort channels = 1;
        const int sampleRate = AudioFormat.CaptionSampleRate;
        const ushort bitsPerSample = 16;
        const ushort blockAlign = channels * (bitsPerSample / 8);
        const uint byteRate = sampleRate * blockAlign;
        uint riffSize = (uint)(WavHeaderBytes - 8) + dataBytes;

        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], riffSize);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], (ushort)WavEncoding.Pcm16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], bitsPerSample);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], dataBytes);
    }

    private void EnsureResampledScratch(int required)
    {
        if (resampledScratch.Length < required)
        {
            resampledScratch = new float[required];
        }
    }

    private void EmitWarning(string message)
    {
        if (onWarning is null)
        {
            return;
        }

        try
        {
            onWarning(message);
        }
        catch
        {
            // Logging errors must never interrupt live audio capture.
        }
    }
}
