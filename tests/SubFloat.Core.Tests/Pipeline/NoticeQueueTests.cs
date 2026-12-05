using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class NoticeQueueTests
{
    [Fact]
    public void A_full_queue_sheds_its_oldest_disposable_entry_and_keeps_the_order()
    {
        var queue = new NoticeQueue<int>(4);
        Assert.Equal(NoticeEnqueueResult.Queued, queue.Enqueue(1, NoticePriority.Kept, out _));
        Assert.Equal(NoticeEnqueueResult.Queued, queue.Enqueue(2, NoticePriority.Disposable, out _));
        Assert.Equal(NoticeEnqueueResult.Queued, queue.Enqueue(3, NoticePriority.Kept, out _));
        Assert.Equal(NoticeEnqueueResult.Queued, queue.Enqueue(4, NoticePriority.Disposable, out _));

        Assert.Equal(NoticeEnqueueResult.QueuedAfterShedding, queue.Enqueue(5, NoticePriority.Kept, out int shed));
        Assert.Equal(2, shed);
        Assert.Equal(NoticeEnqueueResult.QueuedAfterShedding, queue.Enqueue(6, NoticePriority.Disposable, out shed));
        Assert.Equal(4, shed);
        Assert.Equal([1, 3, 5, 6], Drain(queue));
    }

    [Fact]
    public void Kept_entries_are_dropped_only_when_every_capped_entry_is_kept()
    {
        var queue = new NoticeQueue<int>(2);
        queue.Enqueue(1, NoticePriority.Kept, out _);
        queue.Enqueue(2, NoticePriority.Kept, out _);

        Assert.Equal(NoticeEnqueueResult.Dropped, queue.Enqueue(3, NoticePriority.Kept, out _));
        Assert.Equal(NoticeEnqueueResult.Dropped, queue.Enqueue(4, NoticePriority.Disposable, out _));
        Assert.Equal(2, queue.CappedCount);
        Assert.Equal([1, 2], Drain(queue));
    }

    [Fact]
    public void Exempt_entries_are_never_capped_or_shed_and_the_ring_grows_in_order()
    {
        var queue = new NoticeQueue<int>(2);
        var expected = new List<int>();
        for (int i = 0; i < 40; i++)
        {
            var priority = i % 3 == 0 ? NoticePriority.Exempt : NoticePriority.Disposable;
            queue.Enqueue(i, priority, out _);
            if (priority == NoticePriority.Exempt)
            {
                expected.Add(i);
            }
        }

        // The two newest disposable entries survive; every exempt entry is kept.
        expected.AddRange([37, 38]);
        expected.Sort();
        Assert.Equal(2, queue.CappedCount);
        Assert.Equal(expected, Drain(queue));
        Assert.False(queue.TryDequeue(out _));
    }

    [Fact]
    public void Random_traffic_keeps_the_capped_count_bounded_and_drains_in_order()
    {
        var random = new Random(4_242);
        var queue = new NoticeQueue<int>(8);
        int next = 0;
        int last = -1;
        for (int step = 0; step < 10_000; step++)
        {
            if (random.Next(3) == 0)
            {
                if (queue.TryDequeue(out int item))
                {
                    Assert.True(item > last, "Entries leave in the order they arrived.");
                    last = item;
                }
            }
            else
            {
                queue.Enqueue(next++, (NoticePriority)random.Next(1, 3), out _);
            }

            Assert.InRange(queue.CappedCount, 0, 8);
        }
    }

    private static List<int> Drain(NoticeQueue<int> queue)
    {
        var items = new List<int>();
        while (queue.TryDequeue(out int item))
        {
            items.Add(item);
        }

        return items;
    }
}
