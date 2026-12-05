using System.Runtime.CompilerServices;
using SubFloat.Core.Audio;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Plays a PCM16 or float32 WAV file as an audio source (demo and diagnostics), in 100 ms blocks in the file's own
/// format. At speed 1 a block is delivered every 100 ms of the injected clock, at speed N every 100/N ms (at least
/// 1 ms), and at <see cref="double.PositiveInfinity"/> as fast as the reader consumes them.
/// </summary>
/// <remarks>
/// The file opens on the first read and stays open until disposal. A new enumeration continues where the previous one
/// stopped, so a paused pipeline resumes mid-file. One enumeration at a time; a second concurrent one throws
/// <see cref="InvalidOperationException"/>. Failures are typed: <see cref="FileNotFoundException"/>,
/// <see cref="DirectoryNotFoundException"/> or <see cref="UnauthorizedAccessException"/> when the file cannot be
/// opened, <see cref="WavFormatException"/> when it is malformed or truncated, <see cref="IOException"/> on a read
/// error. Memory: one block buffer (100 ms of the file's channels) and a 16 KiB file buffer. The one pacing timer
/// exists only during a paced enumeration.
/// </remarks>
public sealed class FileAudioSource : IAudioSource
{
    private const int BlockMilliseconds = 100;

    private readonly string path;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan? period;
    private FileStream? stream;
    private WavReader? reader;
    private float[]? block;
    private long position;
    private int reading;
    private bool disposed;

    public FileAudioSource(string path, TimeProvider timeProvider, double speed = 1.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (double.IsNaN(speed) || speed <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(speed), speed, "Speed must be positive.");
        }

        this.path = path;
        this.timeProvider = timeProvider;
        period = double.IsPositiveInfinity(speed)
            ? null
            : TimeSpan.FromMilliseconds(Math.Max(1, BlockMilliseconds / speed));
    }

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
                int frames = wav.ReadFrames(buffer);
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
        var file = stream;
        stream = null;
        reader = null;
        block = null;
        return file?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private WavReader Open()
    {
        if (reader is null)
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16 * 1024);
            try
            {
                reader = new WavReader(stream);
            }
            catch
            {
                stream.Dispose();
                stream = null;
                throw;
            }

            block = new float[reader.Format.SampleRate * BlockMilliseconds / 1000 * reader.Format.Channels];
        }

        return reader;
    }
}
