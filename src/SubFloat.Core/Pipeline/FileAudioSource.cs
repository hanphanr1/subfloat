using System.Runtime.CompilerServices;
using SubFloat.Core.Audio;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Plays a PCM16 or float32 WAV file as an audio source (demo and diagnostics), in blocks of up to 100 ms in the
/// file's own format. At speed 1 each block is delivered after its own duration on the injected clock, at speed N
/// after 1/N of it (at least 1 ms), and at <see cref="double.PositiveInfinity"/> as fast as the reader consumes them.
/// </summary>
/// <remarks>
/// The file opens on the first read and stays open until disposal. A new enumeration continues where the previous one
/// stopped, so a paused pipeline resumes mid-file. One enumeration at a time; a second concurrent one throws
/// <see cref="InvalidOperationException"/>. Failures are typed: <see cref="FileNotFoundException"/>,
/// <see cref="DirectoryNotFoundException"/> or <see cref="UnauthorizedAccessException"/> when the file cannot be
/// opened, <see cref="WavFormatException"/> when it is malformed, truncated or above <see cref="MaxSampleRate"/>,
/// <see cref="IOException"/> on a read error. A failure while reading audio closes the file, and every later
/// enumeration fails the same way. Memory: one block buffer of at most 64 KiB (100 ms, or less for very wide formats)
/// and a 16 KiB file buffer, whatever the header claims. The one pacing timer exists only during a paced enumeration.
/// </remarks>
public sealed class FileAudioSource : IAudioSource
{
    /// <summary>The highest input rate the caption resampler accepts.</summary>
    public const int MaxSampleRate = 384_000;

    private const int BlockMilliseconds = 100;
    private const int MaxBlockSamples = 16 * 1024;

    // PeriodicTimer rejects periods above uint.MaxValue - 1 milliseconds; a 1 Hz file has 1-second (1,000 ms) blocks.
    private const long MaxPeriodTicks = (uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond;

    private readonly string path;
    private readonly TimeProvider timeProvider;
    private readonly double speed;
    private Stream? stream;
    private WavReader? reader;
    private float[]? block;
    private TimeSpan? period;
    private Exception? failure;
    private long position;
    private int reading;
    private volatile bool disposed;

    public FileAudioSource(string path, TimeProvider timeProvider, double speed = 1.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (double.IsNaN(speed) || speed <= 0 || (double)TimeSpan.TicksPerSecond / speed > MaxPeriodTicks)
        {
            throw new ArgumentOutOfRangeException(nameof(speed), speed,
                "Speed must be positive and fast enough for the pacing timer (a 1,000 ms block within 49 days).");
        }

        this.path = path;
        this.timeProvider = timeProvider;
        this.speed = speed;
    }

    internal Func<Stream, Stream>? StreamWrapper { get; set; }

    public async IAsyncEnumerable<AudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref reading, 1) == 1)
        {
            throw new InvalidOperationException("The file is already being read.");
        }

        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            var wav = Open();
            float[] buffer = block!;
            using var pacer = period is { } interval ? new PeriodicTimer(interval, timeProvider) : null;
            while (true)
            {
                int frames = Read(wav, buffer);
                if (frames == 0)
                {
                    yield break;
                }

                var frame = new AudioFrame(wav.Format, buffer.AsMemory(0, frames * wav.Format.Channels), position);
                position += frames;
                yield return frame;

                cancellationToken.ThrowIfCancellationRequested();
                if (pacer is not null && wav.RemainingFrames > 0)
                {
                    await pacer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Volatile.Write(ref reading, 0);
        }
    }

    /// <summary>Closes the file. Call after any enumeration has finished.</summary>
    public ValueTask DisposeAsync()
    {
        disposed = true;
        reader = null;
        block = null;
        return Interlocked.Exchange(ref stream, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private WavReader Open()
    {
        if (failure is { } earlier)
        {
            throw earlier is WavFormatException
                ? new WavFormatException("The file failed on an earlier read.", earlier)
                : new IOException("The file failed on an earlier read.", earlier);
        }

        if (reader is not null)
        {
            return reader;
        }

        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16 * 1024);
        Stream source = file;
        try
        {
            if (StreamWrapper is { } wrap)
            {
                source = wrap(file);
            }

            var wav = new WavReader(source);
            var format = wav.Format;
            if (format.SampleRate > MaxSampleRate)
            {
                throw new WavFormatException($"The WAVE sample rate is above the supported {MaxSampleRate} Hz.");
            }

            long frames = Math.Max(1, (long)format.SampleRate * BlockMilliseconds / 1000);
            frames = Math.Min(frames, MaxBlockSamples / format.Channels);
            long blockTicks = frames * TimeSpan.TicksPerSecond / format.SampleRate;
            TimeSpan? nextPeriod = null;
            if (!double.IsPositiveInfinity(speed))
            {
                double scaledTicks = blockTicks / speed;
                if (scaledTicks > MaxPeriodTicks)
                {
                    throw new ArgumentOutOfRangeException(nameof(speed), speed,
                        "Speed is too slow for the pacing timer at this sample rate.");
                }

                long ticks = Math.Max(TimeSpan.TicksPerMillisecond, (long)scaledTicks);
                nextPeriod = TimeSpan.FromTicks(ticks);
            }

            block = new float[frames * format.Channels];
            period = nextPeriod;
            stream = source;
            reader = wav;
            return wav;
        }
        catch
        {
            try
            {
                source.Dispose();
            }
            finally
            {
                if (!ReferenceEquals(source, file))
                {
                    file.Dispose();
                }
            }

            throw;
        }
    }

    private int Read(WavReader wav, float[] buffer)
    {
        try
        {
            return wav.ReadFrames(buffer);
        }
        catch (Exception error)
        {
            // The reader cannot continue after a failed read; release the file and report the same failure later.
            failure = error;
            reader = null;
            block = null;
            Interlocked.Exchange(ref stream, null)?.Dispose();
            throw;
        }
    }
}
