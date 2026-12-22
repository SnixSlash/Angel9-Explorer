namespace Angel9.Render.Scene;

/// <summary>
/// GPU memory bookkeeping: resident items with their size, kept in least-recently-used order.
/// Every frame touches what it draws; <see cref="Trim"/> then evicts the oldest items that the
/// current frame did not use until the total fits the budget. Items the frame uses are never
/// evicted, so a frame that needs more than the budget still draws (and the cache reports it).
/// Not thread-safe: the render thread owns it.
/// </summary>
public sealed class ResidencyCache<TKey, TValue>
    where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _order = new(); // most recently used first
    private readonly Action<TKey, TValue>? _evicted;

    public ResidencyCache(long budgetBytes, Action<TKey, TValue>? evicted = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        Budget = budgetBytes;
        _evicted = evicted;
    }

    public long Budget { get; set; }

    public long UsedBytes { get; private set; }

    public int Count => _entries.Count;

    public bool IsOverBudget => UsedBytes > Budget;

    /// <summary>Items evicted since the cache was made.</summary>
    public long Evictions { get; private set; }

    public bool Contains(TKey key) => _entries.ContainsKey(key);

    /// <summary>Finds an item and marks it used in <paramref name="frame"/>.</summary>
    public bool TryGet(TKey key, long frame, out TValue value)
    {
        if (_entries.TryGetValue(key, out LinkedListNode<Entry>? node))
        {
            Touch(node, frame);
            value = node.Value.Value;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>Finds an item without marking it used.</summary>
    public bool Peek(TKey key, out TValue value)
    {
        if (_entries.TryGetValue(key, out LinkedListNode<Entry>? node))
        {
            value = node.Value.Value;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>Adds (or replaces) an item, used in <paramref name="frame"/>. A replaced item is reported as evicted.</summary>
    public void Add(TKey key, TValue value, long bytes, long frame)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (_entries.TryGetValue(key, out LinkedListNode<Entry>? old))
        {
            Evict(old);
        }

        LinkedListNode<Entry> node = _order.AddFirst(new Entry(key, value, bytes, frame));
        _entries[key] = node;
        UsedBytes += bytes;
    }

    /// <summary>Removes an item without calling the eviction callback; true if it was there.</summary>
    public bool Remove(TKey key, out TValue value)
    {
        if (_entries.Remove(key, out LinkedListNode<Entry>? node))
        {
            _order.Remove(node);
            UsedBytes -= node.Value.Bytes;
            value = node.Value.Value;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>Evicts least-recently-used items not used in <paramref name="frame"/> until the budget is met; returns how many went.</summary>
    public int Trim(long frame)
    {
        int evicted = 0;
        LinkedListNode<Entry>? node = _order.Last;
        while (UsedBytes > Budget && node is not null && node.Value.LastFrame < frame)
        {
            LinkedListNode<Entry>? previous = node.Previous;
            Evict(node);
            evicted++;
            node = previous;
        }

        return evicted;
    }

    /// <summary>Evicts everything.</summary>
    public void Clear()
    {
        while (_order.Last is { } node)
        {
            Evict(node);
        }
    }

    public IEnumerable<TValue> Values => _order.Select(entry => entry.Value);

    private void Touch(LinkedListNode<Entry> node, long frame)
    {
        node.Value = node.Value with { LastFrame = Math.Max(node.Value.LastFrame, frame) };
        if (!ReferenceEquals(_order.First, node))
        {
            _order.Remove(node);
            _order.AddFirst(node);
        }
    }

    private void Evict(LinkedListNode<Entry> node)
    {
        _order.Remove(node);
        _entries.Remove(node.Value.Key);
        UsedBytes -= node.Value.Bytes;
        Evictions++;
        _evicted?.Invoke(node.Value.Key, node.Value.Value);
    }

    private sealed record Entry(TKey Key, TValue Value, long Bytes, long LastFrame);
}
