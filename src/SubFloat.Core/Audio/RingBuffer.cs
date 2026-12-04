namespace SubFloat.Core.Audio;

/// <summary>A fixed-capacity FIFO for one owner. Overflow discards the oldest items.</summary>
/// <remarks>Not thread-safe. Cross-thread capture-to-pipeline handoff must use a bounded drop-oldest channel.</remarks>
public sealed class RingBuffer<T> where T : unmanaged
{
    private readonly T[] buffer;
    private int head;

    public RingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        buffer = new T[capacity];
    }

    public int Capacity => buffer.Length;

    public int Count { get; private set; }

    /// <summary>Appends items and returns the number discarded, including any excess from this write.</summary>
    public int Write(ReadOnlySpan<T> items)
    {
        int discarded = Math.Max(0, items.Length - (Capacity - Count));
        Remove(Math.Min(discarded, Count));

        items = items[^Math.Min(items.Length, Capacity)..];
        int tail = Advance(head, Count);
        int first = Math.Min(items.Length, Capacity - tail);
        items[..first].CopyTo(buffer.AsSpan(tail));
        items[first..].CopyTo(buffer);
        Count += items.Length;
        return discarded;
    }

    public int Read(Span<T> destination)
    {
        int count = Math.Min(destination.Length, Count);
        int first = Math.Min(count, Capacity - head);
        buffer.AsSpan(head, first).CopyTo(destination);
        buffer.AsSpan(0, count - first).CopyTo(destination[first..]);
        Remove(count);
        return count;
    }

    private int Advance(int index, int count)
    {
        int untilWrap = Capacity - index;
        return count < untilWrap ? index + count : count - untilWrap;
    }

    private void Remove(int count)
    {
        head = Advance(head, count);
        Count -= count;
    }
}
