using System.Runtime.CompilerServices;
using SubFloat.Core.Audio;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Replays a WAV file the way a capture device delivers audio (diagnostics and the long-session coverage gate): in
/// 10 ms packets anchored to the clock at the first read. When the reader falls behind, every packet that came due
/// arrives at once instead of the replay slowing down, so an overloaded pipeline sees the same overflow it would see
/// from a real loopback device. <see cref="FileAudioSource"/> paces each block after the previous one, so it hides that.
/// </summary>
/// <remarks>
/// One enumeration per instance; a second one throws <see cref="InvalidOperationException"/>. Memory: one packet
/// buffer and a 16 KiB file buffer. The one pacing timer exists only during the enumeration.
/// </remarks>
public sealed class CaptureReplaySource : IAudioSource
{
    private static readonly TimeSpan PacketDuration = TimeSpan.FromMilliseconds(10);

    private readonly string path;
    private readonly TimeProvider timeProvider;
    private long longestBurstTicks;
    private int started;
    private Stream? stream;

    public CaptureReplaySource(string path, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.path = path;
        this.timeProvider = timeProvider;
    }

    /// <summary>The most audio delivered at once after a stall of the reader (one packet while it keeps up).</summary>
    public TimeSpan LongestBurst => TimeSpan.FromTicks(Volatile.Read(ref longestBurstTicks));

    public async IAsyncEnumerable<AudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref started, 1) == 1)
        {
            throw new InvalidOperationException("The replay has already been started.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16 * 1024);
        stream = file;
        var wav = new WavReader(file);
        AudioFormat format = wav.Format;
        int packetFrames = Math.Max(1, (int)((long)format.SampleRate * PacketDuration.Ticks / TimeSpan.TicksPerSecond));
        float[] packet = new float[packetFrames * format.Channels];
        long emitted = 0;

        using var pacer = new PeriodicTimer(PacketDuration, timeProvider);
        long origin = timeProvider.GetTimestamp();
        while (true)
        {
            await pacer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
            long due = timeProvider.GetElapsedTime(origin).Ticks * format.SampleRate / TimeSpan.TicksPerSecond;
            long burstStart = emitted;
            while (emitted < due)
            {
                int wanted = (int)Math.Min(packetFrames, wav.RemainingFrames);
                if (wanted == 0 || emitted + wanted > due)
                {
                    break;
                }

                int read = wav.ReadFrames(packet.AsSpan(0, wanted * format.Channels));
                if (read == 0)
                {
                    break;
                }

                var frame = new AudioFrame(format, packet.AsMemory(0, read * format.Channels), emitted);
                emitted += read;
                long burstTicks = (emitted - burstStart) * TimeSpan.TicksPerSecond / format.SampleRate;
                if (burstTicks > Volatile.Read(ref longestBurstTicks))
                {
                    Volatile.Write(ref longestBurstTicks, burstTicks);
                }

                yield return frame;
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (wav.RemainingFrames == 0)
            {
                yield break;
            }
        }
    }

    /// <summary>Closes the file. Call after the enumeration has finished.</summary>
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref stream, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
}
