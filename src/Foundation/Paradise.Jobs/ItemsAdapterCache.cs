namespace Paradise.Jobs;

/// <summary>Keeps one dispatch adapter per work-item type, so a pool alternating item types reuses each.</summary>
/// <remarks>
/// A pool runs one wave at a time, so the cache is touched only by the pool's single caller and
/// needs no lock. A linear scan suits the handful of item types a pool sees; the array grows only
/// when a new type first arrives.
/// </remarks>
internal sealed class ItemsAdapterCache
{
    private object[] _adapters = [];
    private int _count;

    public ItemsAdapter<T> Get<T>() where T : IWorkItem
    {
        for (int i = 0; i < _count; i++)
        {
            if (_adapters[i] is ItemsAdapter<T> cached)
                return cached;
        }

        var adapter = new ItemsAdapter<T>();
        if (_count == _adapters.Length)
            Array.Resize(ref _adapters, Math.Max(4, _count * 2));
        _adapters[_count++] = adapter;
        return adapter;
    }
}

/// <summary>Turns a list of work items into the index callback a pool distributes.</summary>
internal sealed class ItemsAdapter<T> where T : IWorkItem
{
    public IReadOnlyList<T> Items = null!;
    public readonly Action<int> Invoker;

    public ItemsAdapter()
    {
        Invoker = Invoke;
    }

    private void Invoke(int index) => Items[index].Invoke();
}
