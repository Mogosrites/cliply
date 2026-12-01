namespace Cliply.Core.Replay;

/// <summary>Growable circular list with O(1) add-last / remove-first and indexed access.</summary>
internal sealed class RingList<T>
{
    private T[] _items;
    private int _head;
    private int _count;

    public RingList(int capacity = 256) => _items = new T[Math.Max(4, capacity)];

    public int Count => _count;

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
            return _items[(_head + index) % _items.Length];
        }
    }

    public T First => this[0];
    public T Last => this[_count - 1];

    public void AddLast(T item)
    {
        if (_count == _items.Length) Grow();
        _items[(_head + _count) % _items.Length] = item;
        _count++;
    }

    public T RemoveFirst()
    {
        if (_count == 0) throw new InvalidOperationException("RingList is empty");
        T item = _items[_head];
        _items[_head] = default!;
        _head = (_head + 1) % _items.Length;
        _count--;
        return item;
    }

    public void Clear()
    {
        Array.Clear(_items);
        _head = 0;
        _count = 0;
    }

    /// <summary>Index of the first element whose key is &gt;= value (list must be sorted by key).</summary>
    public int LowerBound(long value, Func<T, long> key)
    {
        int lo = 0, hi = _count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (key(this[mid]) < value) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private void Grow()
    {
        var next = new T[_items.Length * 2];
        for (int i = 0; i < _count; i++) next[i] = _items[(_head + i) % _items.Length];
        _items = next;
        _head = 0;
    }
}
