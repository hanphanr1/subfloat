namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// A fixed-capacity least-recently-used map. The node of an evicted entry is reused for the new one, so a full cache
/// does not allocate on insert. Not thread-safe (the overlay uses it on the UI thread only).
/// </summary>
public sealed class BoundedLruCache<TKey, TValue>
    where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;
    private readonly LinkedList<Entry> _order = new();

    public BoundedLruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
        _map = new Dictionary<TKey, LinkedListNode<Entry>>(capacity, comparer);
    }

    public int Capacity { get; }

    public int Count => _map.Count;

    public bool TryGet(TKey key, out TValue value)
    {
        if (_map.TryGetValue(key, out LinkedListNode<Entry>? node))
        {
            MoveToFront(node);
            value = node.Value.Value;
            return true;
        }

        value = default!;
        return false;
    }

    public void Set(TKey key, TValue value)
    {
        if (_map.TryGetValue(key, out LinkedListNode<Entry>? existing))
        {
            existing.Value = new Entry(key, value);
            MoveToFront(existing);
            return;
        }

        LinkedListNode<Entry> node;
        if (_map.Count >= Capacity)
        {
            node = _order.Last!;
            _order.RemoveLast();
            _map.Remove(node.Value.Key);
            node.Value = new Entry(key, value);
        }
        else
        {
            node = new LinkedListNode<Entry>(new Entry(key, value));
        }

        _order.AddFirst(node);
        _map.Add(key, node);
    }

    public void Clear()
    {
        _map.Clear();
        _order.Clear();
    }

    private void MoveToFront(LinkedListNode<Entry> node)
    {
        if (!ReferenceEquals(_order.First, node))
        {
            _order.Remove(node);
            _order.AddFirst(node);
        }
    }

    private readonly record struct Entry(TKey Key, TValue Value);
}
