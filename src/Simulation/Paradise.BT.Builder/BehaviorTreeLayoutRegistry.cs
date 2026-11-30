namespace Paradise.BT.Builder;

/// <summary>Compiles each tree layout once and keeps it until the registry is disposed.</summary>
/// <remarks>
/// <para>A <c>FixedBehaviorTree</c> stores a raw pointer into its layout in component bytes, and
/// <c>World.CopyFrom</c> copies those bytes into every snapshot, so a layout must outlive every world
/// and snapshot whose trees use it. The registry gives a host one owner for all of them: a tree is
/// compiled the first time it is asked for, keyed by its type and, for an argument-built tree, by
/// its arguments' equality, and the same layout is returned from then on. Level travel and rebuilt
/// worlds reuse it, and a snapshot taken before travel keeps ticking against it.</para>
/// <para>Layouts are disposed only with the registry. Dispose it after the host has released every
/// world and snapshot that references its layouts (for a <c>SnapshotStream</c>, after the stream is
/// disposed); a tree ticked after that reads freed memory. Callers must not dispose a layout the
/// registry returned. Lookups take a lock, so a render thread may ask while the simulation builds.</para>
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
