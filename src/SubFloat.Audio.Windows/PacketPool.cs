using System.Diagnostics.CodeAnalysis;

namespace SubFloat.Audio.Windows;

/// <summary>
/// Raw capture chunk passed from the WASAPI callback to the resampling loop without heap allocation.
/// <see cref="RelativeEndTicks"/> is the chunk's end time in 100-ns ticks relative to the run's clock origin.
/// </summary>
internal readonly record struct CapturedPacket(
    byte[] Buffer,
    int ByteCount,
    long RelativeEndTicks,
    bool IsDiscontinuity);

/// <summary>
/// Fixed-capacity pre-allocated byte-buffer pool for a single WASAPI capture session.
/// </summary>
/// <remarks>
/// Bounds: allocates exactly <see cref="Capacity"/> buffers of <see cref="ChunkSize"/> bytes (at most
/// <see cref="MaxChunkBytes"/> = 32 KiB per buffer, aligned to the stream's <c>BlockAlign</c>) up front
/// before capture starts. For default settings (capacity 52, 48 kHz stereo float32 = 15,360 B/chunk),
/// total pool RAM is ~780 KiB (≤ 1.66 MiB worst case for 7.1 high-rate streams). <see cref="TryRent"/>
/// and <see cref="Return"/> perform zero allocations and never block on I/O.
/// </remarks>
internal sealed class PacketPool
{
    public const int TargetChunkMilliseconds = 40;
    public const int MaxChunkBytes = 32 * 1024;

    private readonly Lock gate = new();
    private readonly byte[][] free;
    private int available;

    public PacketPool(CaptureWaveFormat format, int capacity)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);

        int blockAlign = format.BlockAlign;
        int maxAligned = Math.Max(blockAlign, MaxChunkBytes - (MaxChunkBytes % blockAlign));
        long targetFrames = Math.Max(1, (long)format.SampleRate * TargetChunkMilliseconds / 1_000);
        long targetBytes = targetFrames * blockAlign;
        ChunkSize = (int)Math.Min(targetBytes, maxAligned);

        free = new byte[capacity][];
        for (int i = 0; i < capacity; i++)
        {
            free[i] = new byte[ChunkSize];
        }

        available = capacity;
    }

    public int Capacity => free.Length;

    public int ChunkSize { get; }

    public bool TryRent([NotNullWhen(true)] out byte[]? buffer)
    {
        lock (gate)
        {
            if (available == 0)
            {
                buffer = null;
                return false;
            }

            buffer = free[--available];
            free[available] = null!;
            return true;
        }
    }

    public void Return(byte[] buffer)
    {
        lock (gate)
        {
            if (available < free.Length)
            {
                free[available++] = buffer;
            }
        }
    }
}

/// <summary>
/// Pre-allocated fixed-capacity drop-oldest ring queue for <see cref="CapturedPacket"/> handoff from the
/// WASAPI capture callback to the consumer loop. Performs zero allocations from the very first write.
/// </summary>
internal sealed class BoundedPacketQueue
{
    private readonly Lock gate = new();
    private readonly CapturedPacket[] ring;
    private int head;
    private int tail;
    private int count;
    private bool completed;

    public BoundedPacketQueue(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ring = new CapturedPacket[capacity];
    }

    /// <summary>
    /// Enqueues <paramref name="packet"/>. If the queue is full, drops the oldest item and returns it in
    /// <paramref name="dropped"/> so the caller can return its buffer to the pool outside the lock.
    /// Returns <see langword="false"/> if the queue has already been completed.
    /// </summary>
    public bool TryWrite(in CapturedPacket packet, out bool droppedOldest, out CapturedPacket dropped)
    {
        lock (gate)
        {
            if (completed)
            {
                droppedOldest = false;
                dropped = default;
                return false;
            }

            if (count == ring.Length)
            {
                droppedOldest = true;
                dropped = ring[head];
                ring[head] = default;
                head = (head + 1) % ring.Length;
                count--;
            }
            else
            {
                droppedOldest = false;
                dropped = default;
            }

            ring[tail] = packet;
            tail = (tail + 1) % ring.Length;
            count++;
            return true;
        }
    }

    public bool TryRead(out CapturedPacket packet)
    {
        lock (gate)
        {
            if (count == 0)
            {
                packet = default;
                return false;
            }

            packet = ring[head];
            ring[head] = default;
            head = (head + 1) % ring.Length;
            count--;
            return true;
        }
    }

    public void Complete()
    {
        lock (gate)
        {
            completed = true;
        }
    }
}
