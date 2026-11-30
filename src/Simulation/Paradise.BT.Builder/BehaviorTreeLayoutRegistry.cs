namespace Paradise.BT.Builder;

/// <summary>Compiles each tree layout once and keeps it until the registry is disposed.</summary>
/// <remarks>
/// <para>A <c>FixedBehaviorTree</c> keeps a raw pointer into its layout in component bytes, which
/// <c>World.CopyFrom</c> copies into every snapshot, so a layout must outlive every world and snapshot
/// that uses it. Keyed by tree type and, for an argument-built tree, by argument equality, the
/// registry hands rebuilt worlds and level travel the same layout, and older snapshots keep ticking.</para>
/// <para>Dispose the registry only after the host has released every world and snapshot using its
/// layouts (for a <c>SnapshotStream</c>, after the stream is disposed); a tree ticked later reads freed
/// memory. Never dispose a layout it returned. Lookups are locked, so any thread may ask.</para>
/// </remarks>
public sealed class BehaviorTreeLayoutRegistry : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Type, BehaviorTreeLayout> _trees = [];
    private readonly Dictionary<(Type Tree, Type Args), object> _argumentTables = [];
    private readonly List<BehaviorTreeLayout> _owned = [];
    private bool _disposed;

    /// <summary>The number of distinct layouts compiled so far.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _owned.Count;
        }
    }

    /// <summary>The layout of <typeparamref name="TTree"/>, compiled on first request.</summary>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public BehaviorTreeLayout<TTree> Get<TTree>()
        where TTree : IBehaviorTreeBuilder
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_trees.TryGetValue(typeof(TTree), out var layout))
            {
                layout = Own(BehaviorTrees.Compile<TTree>());
                _trees.Add(typeof(TTree), layout);
            }
            return new BehaviorTreeLayout<TTree>(layout);
        }
    }

    /// <summary>The layout <typeparamref name="TTree"/> builds from <paramref name="args"/>, compiled the
    /// first time arguments equal to these are asked for.</summary>
    /// <remarks>Arguments are compared with <see cref="EqualityComparer{T}.Default"/> and kept as keys,
    /// so use immutable values, such as records, whose equality is what changes the tree.</remarks>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public BehaviorTreeLayout<TTree> Get<TTree, TArgs>(TArgs args)
        where TTree : IBehaviorTreeBuilder<TArgs>
        where TArgs : notnull
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var key = (typeof(TTree), typeof(TArgs));
            if (!_argumentTables.TryGetValue(key, out var table))
            {
                table = new Dictionary<TArgs, BehaviorTreeLayout>();
                _argumentTables.Add(key, table);
            }
            var layouts = (Dictionary<TArgs, BehaviorTreeLayout>)table;
            if (!layouts.TryGetValue(args, out var layout))
            {
                layout = Own(BehaviorTrees.Compile<TTree, TArgs>(args));
                layouts.Add(args, layout);
            }
            return new BehaviorTreeLayout<TTree>(layout);
        }
    }

    private BehaviorTreeLayout Own<TTree>(BehaviorTreeLayout<TTree> compiled)
    {
        _owned.Add(compiled.Untyped);
        return compiled.Untyped;
    }

    /// <summary>Disposes every layout the registry compiled.</summary>
    /// <remarks>Call only after nothing ticks a tree against them; see the type's remarks.</remarks>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var layout in _owned)
                layout.Dispose();
            _owned.Clear();
            _trees.Clear();
            _argumentTables.Clear();
        }
    }
}
