namespace SubFloat.Core.Pipeline;

/// <summary>How the notification queue treats an entry when its cap is reached.</summary>
internal enum NoticePriority
{
    /// <summary>Never counted against the cap and never discarded; its producers bound how many exist.</summary>
    Exempt,

    /// <summary>Counted against the cap; discarded only when every capped entry is also kept.</summary>
    Kept,

    /// <summary>Counted against the cap; superseded by later entries, so it is shed first.</summary>
    Disposable,
}

internal enum NoticeEnqueueResult
{
    Queued,

    /// <summary>The entry was queued after the oldest disposable entry was removed to make room.</summary>
    QueuedAfterShedding,

    /// <summary>The cap was reached with no disposable entry to shed, so the new entry was discarded.</summary>
    Dropped,
}

/// <summary>
/// FIFO for the notification worker. At most <see cref="Capacity"/> kept and disposable entries are queued at once;
/// exempt entries are not capped. Not thread-safe: the caller serialises access.
/// </summary>
/// <remarks>
/// When the cap is reached, the oldest disposable entry is removed (an O(<see cref="Capacity"/>) shift that only
/// happens under overload) so the new entry fits; a new entry is discarded only when no disposable entry is queued.
/// The ring grows to hold the capped entries plus the exempt ones and is reused afterwards.
/// </remarks>
internal sealed class NoticeQueue<T>(int capacity) where T : struct
{
    private Entry[] slots = new Entry[16];
    private int head;
    private int count;
    private int capped;
    private int disposable;

    public int Capacity { get; } = capacity;

    /// <summary>Kept and disposable entries currently queued.</summary>
    public int CappedCount => capped;

    public NoticeEnqueueResult Enqueue(in T item, NoticePriority priority, out T shed)
    {
        shed = default;
        var result = NoticeEnqueueResult.Queued;
        if (priority != NoticePriority.Exempt && capped == Capacity)
        {
            if (disposable == 0)
            {
                return NoticeEnqueueResult.Dropped;
            }

            shed = RemoveOldestDisposable();
            result = NoticeEnqueueResult.QueuedAfterShedding;
        }

        if (count == slots.Length)
        {
            Grow();
        }

        slots[(head + count) % slots.Length] = new Entry(item, priority);
        count++;
        Count(priority, 1);
        return result;
    }

    public bool TryDequeue(out T item)
    {
        if (count == 0)
        {
            item = default;
            return false;
        }

        ref Entry entry = ref slots[head];
        item = entry.Item;
        Count(entry.Priority, -1);
        entry = default;
        head = (head + 1) % slots.Length;
        count--;
        return true;
    }

    private T RemoveOldestDisposable()
    {
        int length = slots.Length;
        int offset = 0;
        while (slots[(head + offset) % length].Priority != NoticePriority.Disposable)
        {
            offset++;
        }

        T removed = slots[(head + offset) % length].Item;

        // Everything older than the removed entry moves one slot towards the tail, keeping the order.
        for (int index = offset; index > 0; index--)
        {
            slots[(head + index) % length] = slots[(head + index - 1) % length];
        }

        slots[head] = default;
        head = (head + 1) % length;
        count--;
        Count(NoticePriority.Disposable, -1);
        return removed;
    }

    private void Count(NoticePriority priority, int delta)
    {
        if (priority != NoticePriority.Exempt)
        {
            capped += delta;
        }

        if (priority == NoticePriority.Disposable)
        {
            disposable += delta;
        }
    }

    private void Grow()
    {
        var larger = new Entry[slots.Length * 2];
        for (int index = 0; index < count; index++)
        {
            larger[index] = slots[(head + index) % slots.Length];
        }

        slots = larger;
        head = 0;
    }

    private readonly record struct Entry(T Item, NoticePriority Priority);
}
