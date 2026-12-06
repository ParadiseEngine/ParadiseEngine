using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Sdf;

/// <summary>A scene's shapes and instances validated and packed once, evaluable on the CPU.</summary>
/// <remarks>The renderer uploads exactly <see cref="Shapes"/> and the packed groups and instances,
/// and <see cref="Distance"/> folds them like the shader does, so picking, collision probes and
/// tests see the field the GPU traces. Storage is reused across <c>Set</c> calls; a field is not
/// thread-safe.</remarks>
public sealed class SdfField
{
    /// <summary>How far a transform's axes may differ in length, relative to their scale, before
    /// it stops counting as a uniform scale.</summary>
    private const float SimilarityTolerance = 1e-3f;

    private SdfShapeGpu[] _shapes = [];
    private float[] _reach = [];
    private SdfBvhNodeGpu[] _nodes = [];
    private int[] _order = [];

    public int Count { get; private set; }

    /// <summary>The packed shapes in fold order, in the layout the shader reads.</summary>
    public ReadOnlySpan<SdfShapeGpu> Shapes => _shapes.AsSpan(0, Count);

    /// <summary>The bounding hierarchy over <see cref="Shapes"/> that the renderer's rays walk to
    /// select their shapes (<see cref="SdfHierarchy"/>).</summary>
    internal ReadOnlySpan<SdfBvhNodeGpu> Hierarchy => _nodes.AsSpan(0, HierarchyCount);

    internal int HierarchyCount { get; private set; }

    /// <summary>The array behind <see cref="Shapes"/>, for builds that work on it from several threads.</summary>
    internal SdfShapeGpu[] Packed => _shapes;

    /// <summary>The instances the field places after its shapes.</summary>
    public int InstanceCount { get; private set; }

    /// <summary>Every group's packed shapes, one group after another, each in its group's own space.</summary>
    internal ReadOnlySpan<SdfShapeGpu> GroupShapes => _groupShapes.AsSpan(0, GroupShapeCount);

    internal int GroupShapeCount { get; private set; }

    /// <summary>The packed instances, in the layout the shader reads.</summary>
    internal ReadOnlySpan<SdfInstanceGpu> Instances => _instances.AsSpan(0, InstanceCount);

    // The arrays behind GroupShapes and Instances, and the instances as the scene placed them, for
    // builds that work on them from several threads.
    internal SdfShapeGpu[] PackedGroupShapes => _groupShapes;
    internal SdfInstanceGpu[] PackedInstances => _instances;
    internal SdfInstance[] PlacedInstances => _placed;

    /// <summary>Whether group <paramref name="group"/> holds an intersection, which reaches
    /// everywhere its instances do.</summary>
    internal bool GroupHasIntersection(int group) => _groupHasIntersection[group];

    /// <summary>The groups packed, and which of them another group names as its stand-in: the
    /// shapes of their instances size no grid cells.</summary>
    internal int GroupCount => _previousGroupCount < 0 ? 0 : _previousGroupCount;

    /// <inheritdoc cref="GroupCount"/>
    internal ReadOnlySpan<bool> StandInGroups => _groupStandsIn.AsSpan(0, GroupCount);

    /// <summary>Group <paramref name="group"/>'s center and the radius about it past which none of its
    /// shapes or blends reach, in its own space.</summary>
    internal Vector4 GroupReach(int group) => _groupReach[group];

    private readonly List<SdfField> _groupFields = [];
    private SdfShapeGpu[] _groupShapes = [];
    private Vector4[] _groupReach = [];
    private int[] _groupFirst = [];
    private bool[] _groupHasIntersection = [];
    private bool[] _groupStandsIn = [];
    private SdfInstanceGpu[] _instances = [];
    private SdfInstance[] _placed = [];

    /// <summary>Replaces the field's shapes, and places no instances.</summary>
    /// <inheritdoc cref="Set(ReadOnlySpan{SdfShape}, IReadOnlyList{SdfShapeGroup}, ReadOnlySpan{SdfInstance})"/>
    public void Set(ReadOnlySpan<SdfShape> shapes) => Set(shapes, [], []);

    /// <summary>Replaces the field's shapes, groups and instances with the scene's.</summary>
    /// <inheritdoc cref="Set(ReadOnlySpan{SdfShape}, IReadOnlyList{SdfShapeGroup}, ReadOnlySpan{SdfInstance})"/>
    public void Set(SdfScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        Set(CollectionsMarshal.AsSpan(scene.Shapes), scene.Groups, CollectionsMarshal.AsSpan(scene.Instances));
    }

    /// <summary>Replaces the field's shapes, groups and instances.</summary>
    /// <remarks>Instances fold as <see cref="SdfScene.Instances"/> describes: each group in its
    /// instance's space, unioned hard after every shape. Packing overwrites the previous scene in
    /// place, so a rejected scene leaves the field empty rather than holding half of two scenes.</remarks>
    /// <exception cref="ArgumentException">A shape's transform is not a finite, invertible
    /// rotation, translation and uniform scale, or its size is not finite; a group holds a plane or
    /// more than <see cref="SdfRenderer.MaxGroupShapes"/> shapes; or an instance names no group or
    /// places it by anything but a rotation, translation and uniform scale.</exception>
    public void Set(ReadOnlySpan<SdfShape> shapes, IReadOnlyList<SdfShapeGroup> groups, ReadOnlySpan<SdfInstance> instances)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var follows = _holds && Count == shapes.Length && InstanceCount == instances.Length && GroupsMatch(groups);
        var groupShapes = GroupShapeCount;
        _holds = false;
        Incremental = false;
        _changedShapes.Clear();
        _changedInstances.Clear();
        Count = 0;
        HierarchyCount = 0;
        InstanceCount = 0;
        GroupShapeCount = 0;
        if (follows)
        {
            GroupShapeCount = groupShapes;
            Incremental = TryPackChangedInstances(groups.Count, instances) && TrySetChangedShapes(shapes);
        }
        if (!Incremental)
        {
            _changedShapes.Clear();
            _changedInstances.Clear();
            GroupShapeCount = 0;
            PackGroups(groups);
            RememberGroups(groups);
            PackInstances(groups.Count, instances);
            SetShapes(shapes);
        }
        Count = shapes.Length;
        InstanceCount = instances.Length;
        _holds = true;
    }

    /// <summary>Whether the last <c>Set</c> repacked only what changed since the one before, as
    /// <see cref="ChangedShapes"/> and <see cref="ChangedInstances"/> list; otherwise it packed everything.</summary>
    internal bool Incremental { get; private set; }

    /// <summary>After an incremental <c>Set</c>, the packed shapes it rewrote, in ascending order:
    /// those the scene changed and those whose margin changed with them.</summary>
    internal ReadOnlySpan<int> ChangedShapes => CollectionsMarshal.AsSpan(_changedShapes);

    /// <summary>After an incremental <c>Set</c>, the instances it packed again, in ascending order.</summary>
    internal ReadOnlySpan<int> ChangedInstances => CollectionsMarshal.AsSpan(_changedInstances);

    /// <summary>Whether the field holds exactly this scene, byte for byte, as the last <c>Set</c> was given it.</summary>
    internal bool Holds(ReadOnlySpan<SdfShape> shapes, IReadOnlyList<SdfShapeGroup> groups, ReadOnlySpan<SdfInstance> instances) =>
        _holds && Count == shapes.Length && InstanceCount == instances.Length
        && MemoryMarshal.AsBytes(shapes).SequenceEqual(MemoryMarshal.AsBytes(_input.AsSpan(0, Count)))
        && MemoryMarshal.AsBytes(instances).SequenceEqual(MemoryMarshal.AsBytes(_placed.AsSpan(0, InstanceCount)))
        && GroupsMatch(groups);

    // Whether the field holds the scene the last Set was given: the scene a next Set compares with.
    private bool _holds;
    private readonly List<int> _changedShapes = [];
    private readonly List<int> _changedInstances = [];
    private SdfShape[] _previousGroupShapes = [];
    private int[] _previousGroupSizes = [];
    // Which group stands in for each, or -1: what sizes the grid's cells (StandInGroups).
    private int[] _previousStandIns = [];
    private int _previousGroupCount = -1;

    private static int StandInOf(SdfShapeGroup group) => group.StandIn is { } standIn ? standIn.Group : -1;

    private bool GroupsMatch(IReadOnlyList<SdfShapeGroup> groups)
    {
        if (_previousGroupCount != groups.Count) return false;
        var at = 0;
        for (var g = 0; g < groups.Count; g++)
        {
            var shapes = CollectionsMarshal.AsSpan(groups[g].Shapes);
            if (_previousGroupSizes[g] != shapes.Length || _previousStandIns[g] != StandInOf(groups[g])
                || !MemoryMarshal.AsBytes(shapes).SequenceEqual(MemoryMarshal.AsBytes(_previousGroupShapes.AsSpan(at, shapes.Length))))
                return false;
            at += shapes.Length;
        }
        return true;
    }

    private void RememberGroups(IReadOnlyList<SdfShapeGroup> groups)
    {
        var total = 0;
        foreach (var group in groups) total += group.Shapes.Count;
        if (_previousGroupShapes.Length < total) _previousGroupShapes = new SdfShape[Math.Max(total, _previousGroupShapes.Length * 2)];
        if (_previousGroupSizes.Length < groups.Count)
        {
            _previousGroupSizes = new int[Math.Max(groups.Count, _previousGroupSizes.Length * 2)];
            _previousStandIns = new int[_previousGroupSizes.Length];
        }
        var at = 0;
        for (var g = 0; g < groups.Count; g++)
        {
            CollectionsMarshal.AsSpan(groups[g].Shapes).CopyTo(_previousGroupShapes.AsSpan(at));
            _previousGroupSizes[g] = groups[g].Shapes.Count;
            _previousStandIns[g] = StandInOf(groups[g]);
            at += groups[g].Shapes.Count;
        }
        _previousGroupCount = groups.Count;
    }

    /// <summary>Lists in <paramref name="changed"/> the items that differ byte for byte, in
    /// ascending order; false, part way, once there are more than <paramref name="most"/>.</summary>
    private static unsafe bool FindChanged<T>(ReadOnlySpan<T> now, ReadOnlySpan<T> before, List<int> changed, int most) where T : unmanaged
    {
        var count = now.Length;
        if (count < ParallelPacking * 8) return FindChanged(now, before, 0, count, changed, most);
        // A part a thread, each listing its own; a part stops once the parts together list too many.
        var parts = Environment.ProcessorCount;
        var found = new List<int>[parts];
        var listed = 0;
        fixed (T* nowAt = now, beforeAt = before)
        {
            var (nowAddress, beforeAddress) = ((nint)nowAt, (nint)beforeAt);
            Parallel.For(0, parts, part =>
            {
                var (from, to) = (part * count / parts, (part + 1) * count / parts);
                var mine = found[part] = [];
                var a = new ReadOnlySpan<T>((void*)nowAddress, count);
                var b = new ReadOnlySpan<T>((void*)beforeAddress, count);
                for (var start = from; start < to && Volatile.Read(ref listed) <= most; start += 4096)
                {
                    var had = mine.Count;
                    FindChanged(a, b, start, Math.Min(to, start + 4096), mine, int.MaxValue);
                    Interlocked.Add(ref listed, mine.Count - had);
                }
            });
        }
        if (listed > most) return false;
        foreach (var part in found) changed.AddRange(part);
        return true;
    }

    private static bool FindChanged<T>(ReadOnlySpan<T> now, ReadOnlySpan<T> before, int from, int to, List<int> changed, int most) where T : unmanaged
    {
        const int Run = 64;
        for (var start = from; start < to; start += Run)
        {
            var length = Math.Min(Run, to - start);
            if (MemoryMarshal.AsBytes(now.Slice(start, length)).SequenceEqual(MemoryMarshal.AsBytes(before.Slice(start, length)))) continue;
            for (var i = start; i < start + length; i++)
            {
                if (MemoryMarshal.AsBytes(now.Slice(i, 1)).SequenceEqual(MemoryMarshal.AsBytes(before.Slice(i, 1)))) continue;
                if (changed.Count == most) return false;
                changed.Add(i);
            }
        }
        return true;
    }

    /// <summary>Past this share of a scene changed, packing all of it again is as quick.</summary>
    private const int ChangedShare = 8;

    /// <summary>Packs again only the instances that changed, of the same groups as before.</summary>
    private bool TryPackChangedInstances(int groups, ReadOnlySpan<SdfInstance> instances)
    {
        if (!FindChanged(instances, _placed.AsSpan(0, instances.Length), _changedInstances, instances.Length / ChangedShare)) return false;
        foreach (var k in _changedInstances)
        {
            _placed[k] = instances[k];
            if (PackInstance(groups, k) is { } problem) throw new ArgumentException(problem);
        }
        return true;
    }

    /// <summary>Packs again only the shapes that changed, and the margins their change reaches,
    /// when no blend radius or bound changed: false, for everything to be packed again, otherwise.</summary>
    private bool TrySetChangedShapes(ReadOnlySpan<SdfShape> shapes)
    {
        var changed = _changedShapes;
        if (!FindChanged(shapes, _input.AsSpan(0, shapes.Length), changed, shapes.Length / ChangedShare)) return false;
        if (changed.Count == 0) return true;
        if (_repacked.Length < changed.Count) _repacked = new SdfShapeGpu[Math.Max(changed.Count, _repacked.Length * 2)];
        if (!ParallelMargins || changed.Count < ParallelPacking)
        {
            for (var c = 0; c < changed.Count; c++)
            {
                var i = changed[c];
                var packed = Pack(in shapes[i], i);
                // Margins follow from the shapes' blend radii, bounds and centers in list order: a radius or
                // a bound that changes can move the grids that find them, so everything is packed again.
                if (packed.Params != _shapes[i].Params || packed.Bounds.W != _shapes[i].Bounds.W) return false;
                _repacked[c] = packed;
            }
        }
        else if (!PackChangedInParallel(shapes))
        {
            return false;
        }
        if (!MoveMargins(shapes.Length)) return false;
        foreach (var i in changed) _input[i] = shapes[i];
        return true;
    }

    private SdfShapeGpu[] _repacked = [];
    // The changed shapes as given, for the threads that pack them.
    private SdfShape[] _changedInput = [];

    /// <summary>Packs the changed shapes into <see cref="_repacked"/> on several threads, as the loop
    /// one at a time does: false where a blend radius or a bound changed. A rejected shape is
    /// reported as that loop, or the whole pack it falls back to, reports it: the first in the list.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool PackChangedInParallel(ReadOnlySpan<SdfShape> shapes)
    {
        var changed = _changedShapes;
        if (_changedInput.Length < changed.Count) _changedInput = new SdfShape[_repacked.Length];
        for (var c = 0; c < changed.Count; c++) _changedInput[c] = shapes[changed[c]];
        var count = changed.Count;
        var chunks = Math.Min(Environment.ProcessorCount * 4, (count + 255) / 256);
        var rejected = int.MaxValue;
        ArgumentException? rejection = null;
        var regrown = 0;
        Parallel.For(0, chunks, chunk =>
        {
            for (int c = chunk * count / chunks, end = (chunk + 1) * count / chunks; c < end; c++)
            {
                var i = changed[c];
                try
                {
                    var packed = _repacked[c] = Pack(in _changedInput[c], i);
                    if (packed.Params != _shapes[i].Params || packed.Bounds.W != _shapes[i].Bounds.W) Volatile.Write(ref regrown, 1);
                }
                catch (ArgumentException exception)
                {
                    lock (_changedInput)
                    {
                        if (i < rejected) (rejected, rejection) = (i, exception);
                    }
                    return;
                }
            }
        });
        if (rejection is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(rejection);
        return regrown == 0;
    }

    // The passes over the shapes run once a frame while a scene moves: they are compiled optimized
    // from the first, rather than run as the JIT's first code for dozens of frames.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void SetShapes(ReadOnlySpan<SdfShape> shapes)
    {
        if (_shapes.Length < shapes.Length) _shapes = new SdfShapeGpu[Math.Max(shapes.Length, _shapes.Length * 2)];
        if (_input.Length < shapes.Length) _input = new SdfShape[_shapes.Length];
        shapes.CopyTo(_input);
        if (shapes.Length < ParallelPacking)
        {
            for (var i = 0; i < shapes.Length; i++) _shapes[i] = Pack(in _input[i], i);
        }
        else
        {
            PackInParallel(shapes.Length);
        }

        // A shape's blend, or a later shape's, can carry its influence past its bounds; the margin
        // is how far a ray must stay away before the renderer may leave the shape out of it.
        if (_reach.Length < shapes.Length) _reach = new float[_shapes.Length];
        _blends.Begin(_shapes, shapes.Length);
        _blends.BinWhole(shapes.Length);
        _hardReady = false;
        _planeBlends.Clear();
        if (ParallelMargins && shapes.Length >= ParallelMarginsFrom && _blends.CanSplit)
        {
            ReachInParallel(shapes.Length);
        }
        else
        {
            for (var i = shapes.Length - 1; i >= 0; i--)
            {
                var reach = _blends.Reach(_shapes, _reach, i);
                _reach[i] = reach;
                _blends.Add(_shapes, reach, i);
                if (!(_shapes[i].Bounds.W < UnboundedRadius) && _shapes[i].Params.Z > 0f)
                    _planeBlends.Add((i, _planeBlends.Count > 0 ? MathF.Max(reach, _planeBlends[^1].Reach) : reach));
            }
        }
        var count = shapes.Length;
        if (!ParallelMargins || count < ParallelPacking)
        {
            for (var i = 0; i < count; i++) _shapes[i].Cull = Cull(in _shapes[i], _reach[i]);
        }
        else
        {
            Parallel.For(0, (count + 4095) / 4096, part =>
            {
                for (int i = part * 4096, end = Math.Min(count, i + 4096); i < end; i++) _shapes[i].Cull = Cull(in _shapes[i], _reach[i]);
            });
        }
    }

    /// <summary>Whether <c>Set</c> may find blend margins on several threads: the whole pass from
    /// 16,384 shapes (<see cref="ReachInParallel"/>), and, with many shapes changed, their packing
    /// and the margins of those that do not blend. Off by default: every margin is found on the
    /// calling thread.</summary>
    /// <remarks>Either way every margin comes out the same to the bit, so it may change between any
    /// two <c>Set</c> calls. On, a scene that moves whole or in large part takes less time on the
    /// calling thread, as much as the cores free beside it allow; it pays where the CPU, rather than
    /// the GPU, bounds the frame. Packing many shapes, and finding which changed, use several threads
    /// either way.</remarks>
    public bool ParallelMargins { get; set; }

    /// <summary>Shapes from which the whole pass finds margins on several threads, with
    /// <see cref="ParallelMargins"/> on; below, the threads cost more than they save. Tests lower it.</summary>
    internal int ParallelMarginsFrom { get; set; } = 16384;

    /// <summary>The slabs <see cref="ReachInParallel"/> splits a scene into, one a thread: about one a
    /// core, as more slabs leave more shapes near their edges to find again. Tests change it.</summary>
    internal int MarginSlabs { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    private readonly List<int> _suspects = [];

    /// <summary>The whole pass's margins, found on several threads, the same to the bit as found
    /// one shape at a time; for a scene no blending plane of which comes after a bounded shape
    /// (<see cref="BlendGrid.CanSplit"/>).</summary>
    /// <remarks>
    /// <para>A shape's reach depends only on the shapes after it, through the largest of the reaches
    /// carried to it, so the reaches have one answer. A reach found from fewer of the blends after
    /// it, or from lower reaches of theirs, is never larger than that answer.</para>
    /// <list type="number">
    /// <item>The bounded blends are split into slabs across the scene. Each slab finds its blends'
    /// reaches from its own blends alone, on a thread of its own (<see cref="BlendGrid.ReachSlabs"/>).
    /// That can only fall short, and only for a blend a blend of another slab might reach, which
    /// it lists.</item>
    /// <item>Those are found again from every blend, last first, as <see cref="MoveMargins"/> finds
    /// a moved shape's, and a reach that rises queues the blends before it that it may raise in turn
    /// (<see cref="BlendGrid.RaiseWhole"/>). Every blend not queued already has the reach the
    /// blends after it give it, so each comes out as the pass one shape at a time finds it.</item>
    /// <item>The bounded shapes that do not blend carry no reach to another, so they are found
    /// last, on several threads, from the blends' (<see cref="BlendGrid.ReachHardShapes"/>); then the
    /// unbounded ones (<see cref="BlendGrid.EndSlabs"/>).</item>
    /// </list>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReachInParallel(int count)
    {
        _blends.ReachSlabs(_shapes, _reach, Math.Max(1, MarginSlabs), _suspects);
        EnsureQueue(count);
        foreach (var k in _suspects) Queue(k);
        while (_pending.TryDequeue(out var k, out _))
        {
            _queued[k] = false;
            var before = _reach[k];
            // No blending plane comes after a bounded shape.
            var reach = _blends.Reach(_shapes, _reach, k, 0f);
            if (reach == before) continue;
            _reach[k] = reach;
            _blends.RaiseWhole(this, _shapes, k, before, reach);
        }
        _blends.ReachHardShapes(_shapes, _reach, count);
        _blends.EndSlabs(_shapes, _reach, _planeBlends);
    }

    private void EnsureQueue(int count)
    {
        if (_queued.Length >= count) return;
        _queued = new bool[_shapes.Length];
        _moved = new bool[_shapes.Length];
        _movedFrom = new Vector3[_shapes.Length];
    }

    /// <summary>Bins the bounded shapes that do not blend, for the blends that move or rise to find.</summary>
    private void BinHardShapes(int count)
    {
        if (_hardReady) return;
        _hard.Begin(_shapes, count, hard: true);
        _hard.InsertAll(_shapes);
        _hardReady = true;
    }

    private static Vector4 Cull(in SdfShapeGpu shape, float reach) =>
        // An intersection removes everything outside it, so no ray is beyond its reach.
        new(RayMarginPerBlend * reach, (SdfOperation)shape.Params.Y == SdfOperation.Intersection ? 1f : 0f, 0f, 0f);

    // The blending planes, last first, each with the largest reach of it and the blending planes
    // after it: what every shape before it starts its reach from.
    private readonly List<(int Index, float Reach)> _planeBlends = [];

    /// <summary>The largest reach of a blending plane after shape <paramref name="index"/>.</summary>
    private float PlaneReachAfter(int index)
    {
        var reach = 0f;
        foreach (var (plane, after) in _planeBlends)
        {
            if (plane <= index) break;
            reach = after;
        }
        return reach;
    }

    // The bounded shapes that do not blend, binned as the blends are, for the moves of later blends
    // to find: built the first time a scene moves after it was packed whole.
    private readonly BlendGrid _hard = new();
    private bool _hardReady;
    private readonly PriorityQueue<int, int> _pending = new();
    private bool[] _queued = [];
    private bool[] _moved = [];
    private readonly List<int> _remarked = [];

    /// <summary>Puts the changed shapes, packed in <see cref="_repacked"/>, in place, and finds the
    /// margins that change with them: a shape's margin depends only on the later blends that reach
    /// it, so only shapes before a moved blend, near where it was or where it is, can change, and
    /// through them the shapes before them that they carry a margin to. False where a blending
    /// plane's margin changes, which reaches every shape before it: then everything is packed again.</summary>
    /// <remarks>The blends are visited last first, as the whole pass visits them, so a blend's
    /// margin is found once every later one is final; it is found as the whole pass finds it, from
    /// the same later blends, and comes out the same to the bit. A shape that does not blend
    /// carries no margin to another, so those queued are found once every blend is.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool MoveMargins(int count)
    {
        var changed = _changedShapes;
        if (!_blends.HasCells)
        {
            // No bounded shape blends: no margin depends on where a shape is.
            for (var c = 0; c < changed.Count; c++)
            {
                _repacked[c].Cull = _shapes[changed[c]].Cull;
                _shapes[changed[c]] = _repacked[c];
            }
            return true;
        }
        _blends.Link();
        BinHardShapes(count);
        EnsureQueue(count);

        // Each moved shape is found again; a moved blend, once it is, queues the shapes it may have
        // carried a margin to from where it was, which all come after it.
        foreach (var i in changed)
        {
            ref readonly var shape = ref _shapes[i];
            if (!(shape.Bounds.W < UnboundedRadius)) continue;
            _moved[i] = true;
            _movedFrom[i] = Center(in shape);
            Queue(i);
        }
        for (var c = 0; c < changed.Count; c++)
        {
            var i = changed[c];
            var (from, to) = (Center(in _shapes[i]), Center(in _repacked[c]));
            _repacked[c].Cull = _shapes[i].Cull;
            _shapes[i] = _repacked[c];
            if (!_moved[i]) continue;
            if (_shapes[i].Params.Z > 0f) _blends.Move(_shapes, i, from, to, _reach[i]);
            else _hard.Move(_shapes, i, from, to, 0f);
        }

        _remarked.Clear();
        _hardQueued.Clear();
        while (_pending.TryDequeue(out var k, out _))
        {
            _queued[k] = false;
            ref readonly var shape = ref _shapes[k];
            // A shape that does not blend carries no reach to another: it is found once the blends are.
            if (!(shape.Params.Z > 0f))
            {
                _hardQueued.Add(k);
                continue;
            }
            var before = _reach[k];
            var reach = _blends.Reach(_shapes, _reach, k, PlaneReachAfter(k));
            if (reach != before)
            {
                _reach[k] = reach;
                _remarked.Add(k);
                _blends.Raise(_shapes, k, Center(in shape), reach);
            }
            // To the shapes it may have carried a margin to from where it was, or may carry one to now.
            if (_moved[k] || reach != before)
                Remark(k, _moved[k] ? _movedFrom[k] : Center(in shape), before, Center(in shape), reach);
        }
        ReachHardQueued();
        foreach (var i in changed) _moved[i] = false;
        if (_remarked.Count > 0 && !RemarkPlanes(count)) return false;

        foreach (var i in _remarked) _shapes[i].Cull = Cull(in _shapes[i], _reach[i]);
        if (_remarked.Count > 0)
        {
            changed.AddRange(_remarked);
            changed.Sort();
            var kept = 1;
            for (var c = 1; c < changed.Count; c++)
                if (changed[c] != changed[kept - 1]) changed[kept++] = changed[c];
            changed.RemoveRange(kept, changed.Count - kept);
        }
        return true;
    }

    /// <summary>Queues the bounded shapes before blend <paramref name="index"/> whose reach it may
    /// have changed, now that its own is found: it carried <paramref name="lost"/> from
    /// <paramref name="from"/>, and carries <paramref name="gained"/> from <paramref name="to"/>,
    /// each to the shapes <see cref="BlendGrid.Reach(SdfShapeGpu[], float[], int, float)"/> finds it reaches.</summary>
    /// <remarks>
    /// <para>A shape's reach is the largest of its own, a blending plane's after it, and those
    /// carried to it. So the blend changes it only by carrying it more than it has, or by no
    /// longer carrying what it has: a reach it carried that was the largest, more than the shape's
    /// own and the planes' give it, and that it does not carry as far now. Only those shapes are
    /// queued; every other keeps its reach to the bit.</para>
    /// <para>The shapes queued all come before the blend, and are found again after it, so their
    /// reach is read here as it was. A shape that moved is queued anyway: every other one is where
    /// it was.</para>
    /// </remarks>
    private void Remark(int index, Vector3 from, float lost, Vector3 to, float gained)
    {
        _blends.Within(this, _shapes, index, from, lost, to, gained);
        _hard.Within(this, _shapes, index, from, lost, to, gained);
    }

    // Where each moved shape was, while its margins are found again.
    private Vector3[] _movedFrom = [];

    // The queued shapes that do not blend, and their reaches found.
    private readonly List<int> _hardQueued = [];
    private float[] _hardReaches = [];

    /// <summary>Finds the reach of the queued shapes that do not blend, once every blend's is found,
    /// on several threads if there are many and <see cref="ParallelMargins"/> is on: none depends on
    /// another's.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReachHardQueued()
    {
        var queued = _hardQueued;
        if (queued.Count == 0) return;
        if (_hardReaches.Length < queued.Count) _hardReaches = new float[Math.Max(queued.Count, _hardReaches.Length * 2)];
        var reaches = _hardReaches;
        if (!ParallelMargins || queued.Count < ParallelPacking)
        {
            for (var q = 0; q < queued.Count; q++) reaches[q] = _blends.Reach(_shapes, _reach, queued[q], PlaneReachAfter(queued[q]));
        }
        else
        {
            Parallel.For(0, (queued.Count + 255) / 256, part =>
            {
                for (int q = part * 256, end = Math.Min(queued.Count, q + 256); q < end; q++)
                    reaches[q] = _blends.Reach(_shapes, _reach, queued[q], PlaneReachAfter(queued[q]));
            });
        }
        for (var q = 0; q < queued.Count; q++)
        {
            var k = queued[q];
            if (reaches[q] == _reach[k]) continue;
            _reach[k] = reaches[q];
            _remarked.Add(k);
        }
    }

    /// <summary>Whether shape <paramref name="index"/>, of reach <paramref name="reach"/>, may owe
    /// it to a blend that carried it <paramref name="lost"/>: not where its own blend radius or a
    /// blending plane after it gives it as much.</summary>
    private bool MayOwe(int index, float reach, float lost) =>
        lost >= reach && lost > MathF.Max(_shapes[index].Params.Z, PlaneReachAfter(index));

    private void Queue(int index)
    {
        if (_queued[index]) return;
        _queued[index] = true;
        _pending.Enqueue(index, -index);
    }

    /// <summary>The planes' margins again, as the whole pass finds them: the largest reach of the
    /// blends after them. False where a blending plane's changes.</summary>
    private bool RemarkPlanes(int count)
    {
        var planes = 0f;
        var bounded = 0f;
        for (var i = count - 1; i >= 0; i--)
        {
            ref readonly var shape = ref _shapes[i];
            var blends = shape.Params.Z > 0f;
            if (shape.Bounds.W < UnboundedRadius)
            {
                if (blends) bounded = MathF.Max(bounded, _reach[i]);
                continue;
            }
            var reach = MathF.Max(MathF.Max(shape.Params.Z, planes), bounded);
            if (reach != _reach[i])
            {
                if (blends) return false;
                _reach[i] = reach;
                _shapes[i].Cull = Cull(in _shapes[i], reach);
                _remarked.Add(i);
            }
            if (blends) planes = MathF.Max(planes, reach);
        }
        return true;
    }

    /// <summary>Packs every group as a field of its own, one after another in
    /// <see cref="GroupShapes"/>, with the sphere around its shapes' bounds and blend margins.</summary>
    private void PackGroups(IReadOnlyList<SdfShapeGroup> groups)
    {
        while (_groupFields.Count < groups.Count) _groupFields.Add(new SdfField());
        if (_groupReach.Length < groups.Count)
        {
            var capacity = Math.Max(groups.Count, _groupReach.Length * 2);
            _groupReach = new Vector4[capacity];
            _groupFirst = new int[capacity];
            _groupHasIntersection = new bool[capacity];
            _groupStandsIn = new bool[capacity];
        }
        Array.Clear(_groupStandsIn, 0, groups.Count);
        var total = 0;
        for (var g = 0; g < groups.Count; g++)
        {
            var shapes = CollectionsMarshal.AsSpan(groups[g].Shapes);
            if (shapes.Length > SdfRenderer.MaxGroupShapes)
                throw new ArgumentException($"SDF group {g}: a group holds at most {SdfRenderer.MaxGroupShapes} shapes.");
            if (groups[g].StandIn is { } standIn)
            {
                if ((uint)standIn.Group >= (uint)groups.Count || standIn.Group == g)
                    throw new ArgumentException($"SDF group {g}: its stand-in, group {standIn.Group}, is not another group of the scene.");
                RefuseStandInSize(g, standIn);
                _groupStandsIn[standIn.Group] = true;
            }
            var field = _groupFields[g];
            try
            {
                field.Set(shapes);
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"SDF group {g}: {exception.Message}", exception);
            }
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            var intersects = false;
            foreach (ref readonly var shape in field.Shapes)
            {
                if (!(shape.Bounds.W < UnboundedRadius))
                    throw new ArgumentException($"SDF group {g}: a plane has no bounds an instance could place.");
                min = Vector3.Min(min, Center(in shape));
                max = Vector3.Max(max, Center(in shape));
                intersects |= shape.Cull.Y >= 0.5f;
            }
            var center = field.Count > 0 ? (min + max) * 0.5f : Vector3.Zero;
            var reach = 0f;
            foreach (ref readonly var shape in field.Shapes)
                reach = MathF.Max(reach, Vector3.Distance(Center(in shape), center) + shape.Bounds.W + shape.Cull.X);
            _groupReach[g] = new Vector4(center, reach);
            _groupFirst[g] = total;
            _groupHasIntersection[g] = intersects;
            total += field.Count;
        }
        if (_groupShapes.Length < total) _groupShapes = new SdfShapeGpu[Math.Max(total, _groupShapes.Length * 2)];
        for (var g = 0; g < groups.Count; g++) _groupFields[g].Shapes.CopyTo(_groupShapes.AsSpan(_groupFirst[g]));
        GroupShapeCount = total;
        RefuseLoopingStandIns(groups);
    }

    /// <summary>Refuses a stand-in size that is not finite and not negative.</summary>
    /// <remarks>The size packs nothing, so a field that holds its groups never sees it change:
    /// <see cref="SdfStandIns"/> checks it again whenever it reads it.</remarks>
    internal static void RefuseStandInSize(int group, SdfStandIn standIn)
    {
        if (!(standIn.Pixels >= 0f) || float.IsPositiveInfinity(standIn.Pixels))
            throw new ArgumentException($"SDF group {group}: its stand-in's size in pixels must be finite and not negative.");
    }

    /// <summary>Refuses stand-ins that lead back to a group they stand in for: a chain of them has to
    /// end for the renderer to choose one.</summary>
    private static void RefuseLoopingStandIns(IReadOnlyList<SdfShapeGroup> groups)
    {
        for (var g = 0; g < groups.Count; g++)
        {
            var at = g;
            for (var hops = 0; groups[at].StandIn is { } standIn; hops++)
            {
                if (hops == groups.Count) throw new ArgumentException($"SDF group {g}: its stand-ins lead back to a group they stand in for.");
                at = standIn.Group;
            }
        }
    }

    /// <summary>Packs every instance: its inverse transform, its group's shapes and scale, and the
    /// world sphere outside which neither its group's shapes nor their blends reach.</summary>
    private void PackInstances(int groups, ReadOnlySpan<SdfInstance> instances)
    {
        if (_instances.Length < instances.Length)
        {
            _instances = new SdfInstanceGpu[Math.Max(instances.Length, _instances.Length * 2)];
            _placed = new SdfInstance[_instances.Length];
        }
        instances.CopyTo(_placed);
        // Each instance packs on its own; a rejected one is reported as a sequential pack would:
        // the first in the list.
        var count = instances.Length;
        var chunks = count < ParallelPacking ? 1 : Math.Min(Environment.ProcessorCount * 4, (count + 255) / 256);
        var rejected = int.MaxValue;
        string? rejection = null;
        void PackChunk(int chunk)
        {
            for (int k = chunk * count / chunks, end = (chunk + 1) * count / chunks; k < end; k++)
            {
                var problem = PackInstance(groups, k);
                if (problem is null) continue;
                lock (_placed)
                {
                    if (k < rejected) (rejected, rejection) = (k, problem);
                }
                return;
            }
        }
        if (chunks == 1) PackChunk(0);
        else Parallel.For(0, chunks, PackChunk);
        if (rejection is not null) throw new ArgumentException(rejection);
    }

    /// <summary>Packs instance <paramref name="k"/>, or says why it cannot be.</summary>
    private string? PackInstance(int groups, int k)
    {
        var instance = _placed[k];
        if ((uint)instance.Group >= (uint)groups)
            return $"SDF instance {k}: group {instance.Group} does not exist.";
        if (!TryInvertSimilarity(instance.Transform, out var inverse, out var scale))
            return $"SDF instance {k}: the transform must be a finite rotation, translation and uniform scale.";
        var reach = _groupReach[instance.Group];
        var count = _groupFields[instance.Group].Count;
        _instances[k] = new SdfInstanceGpu
        {
            WorldToLocal = inverse,
            Bounds = new Vector4(Vector3.Transform(new Vector3(reach.X, reach.Y, reach.Z), instance.Transform), reach.W * scale * 1.001f + 1e-4f),
            // w: 1 where the group holds an intersection, which reaches everywhere its instance does.
            Group = new Vector4(_groupFirst[instance.Group], count, scale, _groupHasIntersection[instance.Group] ? 1f : 0f),
        };
        return null;
    }

    private static Vector3 Center(in SdfShapeGpu shape) => new(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);

    /// <summary>Builds <see cref="Hierarchy"/> over the current shapes. The renderer needs it only
    /// for scenes too large to list and too small for its grid, so <c>Set</c> leaves it out.</summary>
    internal void BuildHierarchy()
    {
        if (_nodes.Length < SdfHierarchy.Capacity(Count)) _nodes = new SdfBvhNodeGpu[SdfHierarchy.Capacity(_shapes.Length)];
        if (_order.Length < Count) _order = new int[_shapes.Length];
        HierarchyCount = SdfHierarchy.Build(_shapes, Count, _nodes, _order);
    }

    private readonly BlendGrid _blends = new();

    /// <summary>Shapes from which packing is split across threads.</summary>
    private const int ParallelPacking = 2048;

    // The shapes the last Set was given, as given.
    private SdfShape[] _input = [];

    /// <summary>Packs each of the first <paramref name="count"/> shapes of <see cref="_input"/> on
    /// whichever thread is free; every shape packs on its own. A rejected shape is reported as a
    /// sequential pack would: the first one in the list.</summary>
    private void PackInParallel(int count)
    {
        var chunks = Math.Min(Environment.ProcessorCount * 4, (count + 255) / 256);
        var rejected = int.MaxValue;
        ArgumentException? rejection = null;
        Parallel.For(0, chunks, chunk =>
        {
            for (int i = chunk * count / chunks, end = (chunk + 1) * count / chunks; i < end; i++)
            {
                try
                {
                    _shapes[i] = Pack(in _input[i], i);
                }
                catch (ArgumentException exception)
                {
                    lock (_input)
                    {
                        if (i < rejected) (rejected, rejection) = (i, exception);
                    }
                    return;
                }
            }
        });
        if (rejection is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(rejection);
    }

    /// <summary>The blending shapes after the one being packed, binned in space, so that a shape
    /// finds the blends that reach it among its neighbors rather than the whole list.</summary>
    /// <remarks>
    /// <para>A shape's reach is the largest blend radius that can carry its influence: its own, or
    /// that of a later blending shape whose margin reaches its bounds. A blend acts only where its
    /// two distances are within its radius, so a later shape blends with this one only near both. A
    /// blending shape passes on the reach of the blends that reach it, which covers chains of
    /// blends; a hard one passes on nothing, since a hard union carries no shape's pull past where
    /// that shape is itself the nearest. A blending plane is unbounded and reaches every shape
    /// before it.</para>
    /// <para>Two shapes that blend lie within 2.5 times a blend radius plus both their bounds. The
    /// blending shapes are binned in two grids: the nine in ten narrowest in cells of 2.5 times the
    /// largest blend radius plus twice their widest, the rest in cells sized by the widest of all. A
    /// shape looks through each grid's cells as far as its own radius, the grid's widest and the
    /// largest blend reach, so the many small shapes of a scene look through small cells however wide
    /// its few largest. A cell whose largest reach cannot raise a shape's is passed by. The answer is
    /// the same maximum the whole list gives.</para>
    /// <para>For the whole pass the blends are laid out cell by cell, each cell's last first
    /// (<see cref="BinWhole"/>), so that a shape reads the blends after it one after another; moves
    /// link them in lists instead (<see cref="Link"/>), which a shape can leave and join.</para>
    /// <para>Begun <c>hard</c>, it bins the bounded shapes that do not blend instead, in cells sized
    /// the same way by their own widths, for <see cref="Within"/> to find.</para>
    /// </remarks>
    private sealed class BlendGrid
    {
        private const int Grids = 2;

        private int[] _heads = [];
        private int[] _next = [];
        // The largest reach binned in each cell: a cell whose largest cannot raise a shape's reach is
        // passed by without walking its list.
        private float[] _cellLargest = [];
        private readonly Vector3[] _origin = new Vector3[Grids];
        private readonly float[] _cell = new float[Grids];
        private readonly float[] _widest = new float[Grids];
        private readonly (int X, int Y, int Z)[] _dims = new (int, int, int)[Grids];
        private readonly int[] _first = new int[Grids];
        private float _narrow;
        private float _smoothest;
        private float _unbounded;
        // The largest reach among the bounded blends binned so far, which every unbounded shape
        // before them is within.
        private float _largestBounded;
        private bool _any;

        /// <summary>Whether the grid has cells: some bounded shape blends.</summary>
        public bool HasCells => _dims[0].X > 0 || _dims[1].X > 0;

        /// <summary>Sizes the grid's cells for the shapes it bins of the first <paramref name="count"/>:
        /// the bounded ones that blend or, <paramref name="hard"/>, those that do not.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Begin(SdfShapeGpu[] shapes, int count, bool hard = false)
        {
            _whole = false;
            var smoothest = 0f;
            var smallest = float.PositiveInfinity;
            var largest = 0f;
            // The shapes it bins, gathered once: the passes below read them rather than every shape.
            if (_binned.Length < count)
            {
                _binned = new int[Math.Max(count, _binned.Length * 2)];
                _binnedSpheres = new Vector4[_binned.Length];
            }
            var (binned, spheres) = (_binned, _binnedSpheres);
            var n = 0;
            var (bounded, splits) = (false, true);
            _unboundedShapes.Clear();
            for (var i = 0; i < count; i++)
            {
                ref readonly var shape = ref shapes[i];
                smoothest = MathF.Max(smoothest, shape.Params.Z);
                if (!(shape.Bounds.W < UnboundedRadius))
                {
                    _unboundedShapes.Add(i);
                    splits &= !(bounded && shape.Params.Z > 0f);
                    continue;
                }
                bounded = true;
                if ((shape.Params.Z > 0f) == hard) continue;
                binned[n] = i;
                spheres[n++] = shape.Bounds;
                smallest = MathF.Min(smallest, shape.Bounds.W);
                largest = MathF.Max(largest, shape.Bounds.W);
            }
            _binnedCount = n;
            _splits = splits;
            _any = smoothest > 0f;
            _smoothest = smoothest;
            _unbounded = 0f;
            _largestBounded = 0f;
            // Nothing bounded blends: no cells, so that nothing reads the last field's.
            Array.Clear(_dims);
            if (!_any || !float.IsFinite(smallest)) return;

            // The radius nine in ten blending shapes are no wider than, to a factor of two: a
            // histogram over powers of two above the smallest.
            Span<int> histogram = stackalloc int[32];
            histogram.Clear();
            var floor = MathF.Max(smallest, 1e-6f);
            var blending = n;
            for (var b = 0; b < n; b++) histogram[Octave(spheres[b].W, floor)]++;
            _narrow = largest;
            for (int octave = 0, below = 0; octave < histogram.Length; octave++)
            {
                below += histogram[octave];
                if (below * 10L < blending * 9L) continue;
                _narrow = MathF.Min(largest, floor * MathF.Pow(2f, octave));
                break;
            }

            Span<Vector3> min = stackalloc Vector3[Grids];
            Span<Vector3> max = stackalloc Vector3[Grids];
            Span<int> members = stackalloc int[Grids];
            min.Fill(new Vector3(float.PositiveInfinity));
            max.Fill(new Vector3(float.NegativeInfinity));
            members.Clear();
            Array.Clear(_widest);
            for (var b = 0; b < n; b++)
            {
                var sphere = spheres[b];
                var g = GridOf(sphere.W);
                members[g]++;
                _widest[g] = MathF.Max(_widest[g], sphere.W);
                var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
                min[g] = Vector3.Min(min[g], center);
                max[g] = Vector3.Max(max[g], center);
            }
            // A dense array of cells over each grid's centers, widened until it holds no more cells
            // than a few per member: wider cells still hold every blend that can reach.
            var cells = 0;
            for (var g = 0; g < Grids; g++)
            {
                _first[g] = cells;
                if (members[g] == 0) continue;
                var cell = MathF.Max(RayMarginPerBlend * smoothest + 2f * _widest[g], 1e-3f);
                var limit = Math.Max(8L * members[g], 64L);
                (int X, int Y, int Z) dims;
                while (true)
                {
                    var extent = (max[g] - min[g]) / cell;
                    dims = ((int)Math.Min(extent.X, 1e6f) + 1, (int)Math.Min(extent.Y, 1e6f) + 1, (int)Math.Min(extent.Z, 1e6f) + 1);
                    if ((long)dims.X * dims.Y * dims.Z <= limit) break;
                    cell *= 1.5f;
                }
                _origin[g] = min[g];
                _cell[g] = cell;
                _dims[g] = dims;
                cells += dims.X * dims.Y * dims.Z;
            }
            if (_heads.Length < cells)
            {
                _heads = new int[Math.Max(cells, _heads.Length * 2)];
                _cellLargest = new float[_heads.Length];
            }
            _heads.AsSpan(0, cells).Fill(-1);
            _cellLargest.AsSpan(0, cells).Clear();
            if (_next.Length < count) _next = new int[Math.Max(count, _next.Length * 2)];
            _cells = cells;
        }

        private int _cells;

        // What Begin gathered: the shapes the grid bins, in order, and their spheres; the unbounded
        // shapes, in order; and whether no blending one comes after a bounded shape.
        private int[] _binned = [];
        private Vector4[] _binnedSpheres = [];
        private int _binnedCount;
        private readonly List<int> _unboundedShapes = [];
        private bool _splits;

        /// <summary>Bins every shape <see cref="Begin"/> found the grid bins, linked in lists.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void InsertAll(SdfShapeGpu[] shapes)
        {
            if (!HasCells) return;
            for (var b = 0; b < _binnedCount; b++)
            {
                var i = _binned[b];
                Insert(shapes, i, Center(in shapes[i]), 0f);
            }
        }

        // Whether the binned shapes are laid out cell by cell (BinWhole) rather than linked in lists.
        private bool _whole;
        // Per cell, where its entries start: those of cell c lie up to the start of cell c + 1.
        private int[] _cellStart = [];
        // The binned shapes cell by cell, each cell's last first, and each shape's cell and entry.
        private Entry[] _entries = [];
        private int[] _cellOf = [];
        private int[] _entryOf = [];

        /// <summary>A binned shape where <see cref="BinWhole"/> lays it: its sphere, its reach once
        /// added (none before), and its index.</summary>
        private struct Entry
        {
            public Vector4 Sphere;
            public float Reach;
            public int Index;
            // Its shape's slab, in ReachSlabs.
            public int Slab;
        }

        /// <summary>Whether <see cref="ReachSlabs"/> can find the reaches of the shapes laid out by
        /// <see cref="BinWhole"/>: some bounded shape blends, and no blending plane comes after a
        /// bounded shape, whose reach would then depend on the plane's, and the plane's on every
        /// bounded blend after it.</summary>
        public bool CanSplit => _whole && _splits;

        private const int Empty = -2;
        private const int Mixed = -1;
        // Bins along the slabs' axis, for slabs of about as many blends each.
        private const int SlabBins = 1024;

        private static int Bin(Vector4 sphere, int axis, float low, float scale) =>
            Math.Clamp((int)((sphere[axis] - low) * scale), 0, SlabBins - 1);

        // The slabs' blends, each slab's last first, and where each starts.
        private int[] _slabShapes = [];
        private int[] _slabStart = [];
        // Per cell: the one slab its entries lie in, Mixed, or Empty; and each slab's largest reach in it.
        private int[] _cellSlab = [];
        private float[] _slabLargest = [];
        private bool[] _suspect = [];

        /// <summary>Finds every bounded blend's reach, on a thread per slab of the scene, from the
        /// blends after it in its own slab, and lists in <paramref name="suspects"/> those a blend of
        /// another slab might reach, whose reach may then fall short (<see cref="SdfField.ReachInParallel"/>).
        /// The others' reaches are those the blends after them give them.</summary>
        /// <remarks>The slabs split the blends' centers about evenly along the axis they spread widest.
        /// A blend of another slab might reach a shape if it would carrying the largest blend radius of
        /// all: then the shape is listed. A thread writes only its own blends' reaches and keeps its own
        /// largest reach per cell, and reads of other slabs' blends only where they are and their index;
        /// the grid's largest per cell are the slabs' largest after.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void ReachSlabs(SdfShapeGpu[] shapes, float[] reaches, int slabs, List<int> suspects)
        {
            suspects.Clear();
            var cells = _cells;
            var entries = _entries;
            var binned = _cellStart[cells];
            // The axis the blends' centers spread widest along, and slabs of about as many each.
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            for (var e = 0; e < binned; e++)
            {
                var sphere = entries[e].Sphere;
                var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
                (min, max) = (Vector3.Min(min, center), Vector3.Max(max, center));
            }
            var extent = max - min;
            var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
            var (low, scale) = (min[axis], SlabBins / MathF.Max(extent[axis], 1e-6f));
            Span<int> histogram = stackalloc int[SlabBins];
            histogram.Clear();
            for (var e = 0; e < binned; e++) histogram[Bin(entries[e].Sphere, axis, low, scale)]++;
            // Each bin's slab: the bins in order, a slab filled to its share before the next.
            Span<int> slabOfBin = stackalloc int[SlabBins];
            for (int b = 0, below = 0; b < SlabBins; b++)
            {
                slabOfBin[b] = Math.Min(slabs - 1, (int)((long)below * slabs / binned));
                below += histogram[b];
            }

            // Each entry's slab, and each cell's.
            if (_slabStart.Length < slabs + 1) _slabStart = new int[slabs + 1];
            var starts = _slabStart.AsSpan(0, slabs + 1);
            starts.Clear();
            if (_cellSlab.Length < cells) _cellSlab = new int[Math.Max(cells, _cellSlab.Length * 2)];
            if (_slabLargest.Length < (long)cells * slabs) _slabLargest = new float[Math.Max((long)cells * slabs, _slabLargest.Length * 2L)];
            _slabLargest.AsSpan(0, cells * slabs).Clear();
            for (var c = 0; c < cells; c++)
            {
                var (from, to) = (_cellStart[c], _cellStart[c + 1]);
                var cellSlab = Empty;
                for (var e = from; e < to; e++)
                {
                    var slab = entries[e].Slab = slabOfBin[Bin(entries[e].Sphere, axis, low, scale)];
                    starts[slab + 1]++;
                    cellSlab = cellSlab == Empty || cellSlab == slab ? slab : Mixed;
                }
                _cellSlab[c] = cellSlab;
            }

            // Each slab's blends, last first.
            for (var s = 1; s <= slabs; s++) starts[s] += starts[s - 1];
            if (_slabShapes.Length < binned) _slabShapes = new int[Math.Max(binned, _slabShapes.Length * 2)];
            if (_suspect.Length < _cellOf.Length) _suspect = new bool[_cellOf.Length];
            Span<int> cursor = stackalloc int[slabs];
            starts[..slabs].CopyTo(cursor);
            for (var b = _binnedCount - 1; b >= 0; b--)
            {
                var i = _binned[b];
                _slabShapes[cursor[entries[_entryOf[i]].Slab]++] = i;
            }

            var (slabShapes, slabStart) = (_slabShapes, _slabStart);
            Parallel.For(0, slabs, slab =>
            {
                for (int at = slabStart[slab], end = slabStart[slab + 1]; at < end; at++)
                {
                    var i = slabShapes[at];
                    var suspect = false;
                    var reach = ReachInSlab(in shapes[i], i, slab, ref suspect);
                    reaches[i] = reach;
                    _suspect[i] = suspect;
                    _entries[_entryOf[i]].Reach = reach;
                    ref var largest = ref _slabLargest[slab * cells + _cellOf[i]];
                    largest = MathF.Max(largest, reach);
                }
            });

            for (var c = 0; c < cells; c++)
            {
                var largest = 0f;
                for (var s = 0; s < slabs; s++) largest = MathF.Max(largest, _slabLargest[s * cells + c]);
                _cellLargest[c] = largest;
            }
            for (var at = 0; at < binned; at++)
                if (_suspect[slabShapes[at]]) suspects.Add(slabShapes[at]);
        }

        /// <summary>Puts blend <paramref name="index"/>'s reach, risen from <paramref name="before"/>
        /// to <paramref name="reach"/>, in the shapes <see cref="BinWhole"/> laid out, and queues on
        /// <paramref name="field"/> the blends before it whose reach it may change, as
        /// <see cref="SdfField.Remark"/> does through the lists.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void RaiseWhole(SdfField field, SdfShapeGpu[] shapes, int index, float before, float reach)
        {
            var cell = _cellOf[index];
            _entries[_entryOf[index]].Reach = reach;
            _cellLargest[cell] = MathF.Max(_cellLargest[cell], reach);
            var center = Center(in shapes[index]);
            var radius = shapes[index].Bounds.W;
            var (entries, starts, queued) = (_entries, _cellStart, field._queued);
            var largest = MathF.Max(before, reach);
            for (var g = 0; g < Grids; g++)
            {
                var dims = _dims[g];
                if (dims.X == 0) continue;
                var far = new Vector3(Padded(RayMarginPerBlend * largest + radius + _widest[g]));
                var (lx, ly, lz) = Cell(g, center - far);
                var (hx, hy, hz) = Cell(g, center + far);
                for (var cz = lz; cz <= hz; cz++)
                for (var cy = ly; cy <= hy; cy++)
                for (var cx = lx; cx <= hx; cx++)
                {
                    var at = _first[g] + cx + dims.X * (cy + dims.Y * cz);
                    for (int e = starts[at], end = starts[at + 1]; e < end; e++)
                    {
                        ref readonly var earlier = ref entries[e];
                        var other = earlier.Index;
                        if (other >= index || queued[other]) continue;
                        var has = earlier.Reach;
                        var gains = reach > has;
                        var owes = field.MayOwe(other, has, before);
                        if (!gains && !owes) continue;
                        var sphere = earlier.Sphere;
                        // As Reach computes it, operand for operand, so that it finds no fewer.
                        var apart = (center - new Vector3(sphere.X, sphere.Y, sphere.Z)).LengthSquared();
                        var now = RayMarginPerBlend * reach + sphere.W + radius;
                        var carries = apart <= now * now;
                        if (gains && carries)
                        {
                            field.Queue(other);
                            continue;
                        }
                        if (!owes) continue;
                        var was = RayMarginPerBlend * before + sphere.W + radius;
                        if (apart <= was * was && !(carries && reach >= before)) field.Queue(other);
                    }
                }
            }
        }

        /// <summary>The reach of every bounded shape that does not blend, on several threads, once every
        /// blend's is found: none depends on another's.</summary>
        public void ReachHardShapes(SdfShapeGpu[] shapes, float[] reaches, int count)
        {
            const int Part = 1024;
            Parallel.For(0, (count + Part - 1) / Part, part =>
            {
                for (int i = part * Part, end = Math.Min(count, i + Part); i < end; i++)
                {
                    if (_cellOf[i] >= 0 || !(shapes[i].Bounds.W < UnboundedRadius)) continue;
                    reaches[i] = Reach(shapes, reaches, i, 0f);
                }
            });
        }

        /// <summary>Shape <paramref name="index"/>'s reach from the blends after it in its own slab, as
        /// <see cref="ReachWhole"/> finds it from all of them; <paramref name="suspect"/> set where a
        /// blend after it in another slab might reach it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private float ReachInSlab(in SdfShapeGpu shape, int index, int slab, ref bool suspect)
        {
            // No blending plane comes after a bounded shape.
            var reach = shape.Params.Z;
            if (reach >= _smoothest) return reach;
            var center = Center(in shape);
            var (entries, starts, cells) = (_entries, _cellStart, _cells);
            var largestAt = slab * cells;
            for (var g = 0; g < Grids; g++)
            {
                var dims = _dims[g];
                if (dims.X == 0) continue;
                var far = new Vector3(Padded(RayMarginPerBlend * _smoothest + shape.Bounds.W + _widest[g]));
                var (lx, ly, lz) = Cell(g, center - far);
                var (hx, hy, hz) = Cell(g, center + far);
                for (var cz = lz; cz <= hz; cz++)
                for (var cy = ly; cy <= hy; cy++)
                {
                    var row = _first[g] + dims.X * (cy + dims.Y * cz);
                    for (var cell = row + lx; cell <= row + hx; cell++)
                    {
                        var cellSlab = _cellSlab[cell];
                        if (cellSlab == slab)
                        {
                            if (_slabLargest[largestAt + cell] <= reach) continue;
                        }
                        else if (cellSlab == Empty || (suspect && cellSlab != Mixed))
                        {
                            continue;
                        }
                        for (int e = starts[cell], end = starts[cell + 1]; e < end; e++)
                        {
                            ref readonly var later = ref entries[e];
                            if (later.Index <= index) break;
                            var sphere = later.Sphere;
                            var apart = (new Vector3(sphere.X, sphere.Y, sphere.Z) - center).LengthSquared();
                            if (later.Slab != slab)
                            {
                                // With the largest reach it could carry, compared as Reach compares it.
                                var most = RayMarginPerBlend * _smoothest + shape.Bounds.W + sphere.W;
                                suspect |= apart <= most * most;
                                continue;
                            }
                            var carried = later.Reach;
                            if (carried <= reach) continue;
                            var within = RayMarginPerBlend * carried + shape.Bounds.W + sphere.W;
                            if (apart <= within * within) reach = carried;
                        }
                    }
                }
            }
            return reach;
        }

        /// <summary>Finds the unbounded shapes' reaches once every bounded shape's is found, each from
        /// the blending planes and bounded blends after it, as the pass one shape at a time finds them,
        /// and lists the blending planes in <paramref name="planeBlends"/> as that pass does.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void EndSlabs(SdfShapeGpu[] shapes, float[] reaches, List<(int Index, float Reach)> planeBlends)
        {
            // The unbounded shapes, last first, each from the bounded blends after it and the
            // blending planes after it, as the pass one shape at a time finds them.
            var (planes, bounded) = (0f, 0f);
            var b = _binnedCount - 1;
            for (var u = _unboundedShapes.Count - 1; u >= 0; u--)
            {
                var i = _unboundedShapes[u];
                for (; b >= 0 && _binned[b] > i; b--) bounded = MathF.Max(bounded, reaches[_binned[b]]);
                var reach = reaches[i] = MathF.Max(MathF.Max(shapes[i].Params.Z, planes), bounded);
                if (!(shapes[i].Params.Z > 0f)) continue;
                planes = MathF.Max(planes, reach);
                planeBlends.Add((i, planes));
            }
            for (; b >= 0; b--) bounded = MathF.Max(bounded, reaches[_binned[b]]);
            (_largestBounded, _unbounded) = (bounded, planes);
        }

        /// <summary>Lays out every shape the grid bins, cell by cell, before the whole pass adds them
        /// last first: within a cell they lie last first, so the shapes after any one are the cell's
        /// first entries, and a cell's entries are read one after another rather than through a list.</summary>
        /// <remarks>A shape's entry carries no reach until it is added, and is passed by until then,
        /// as a shape not yet binned is. <see cref="Link"/> links them in lists for the moves that follow.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void BinWhole(int count)
        {
            _whole = false;
            if (!HasCells) return;
            var cells = _cells;
            if (_cellStart.Length < cells + 1) _cellStart = new int[Math.Max(cells + 1, _cellStart.Length * 2)];
            if (_cellOf.Length < count)
            {
                _cellOf = new int[Math.Max(count, _cellOf.Length * 2)];
                _entryOf = new int[_cellOf.Length];
            }
            var starts = _cellStart.AsSpan(0, cells + 1);
            starts.Clear();
            var binned = _binnedCount;
            _cellOf.AsSpan(0, count).Fill(-1);
            for (var b = 0; b < binned; b++)
            {
                var sphere = _binnedSpheres[b];
                var cell = CellIndex(sphere.W, new Vector3(sphere.X, sphere.Y, sphere.Z));
                _cellOf[_binned[b]] = cell;
                starts[cell]++;
            }
            // Each cell's end, then filled from its end in index order, which leaves each start.
            for (var c = 1; c <= cells; c++) starts[c] += starts[c - 1];
            if (_entries.Length < binned) _entries = new Entry[Math.Max(binned, _entries.Length * 2)];
            for (var b = 0; b < binned; b++)
            {
                var i = _binned[b];
                var at = --starts[_cellOf[i]];
                _entries[at] = new Entry { Sphere = _binnedSpheres[b], Index = i };
                _entryOf[i] = at;
            }
            _whole = true;
        }

        /// <summary>Links the shapes <see cref="BinWhole"/> laid out in lists, with the reaches added,
        /// for shapes to move between cells.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Link()
        {
            if (!_whole) return;
            _whole = false;
            for (var b = 0; b < _binnedCount; b++)
            {
                var i = _binned[b];
                var cell = _cellOf[i];
                _next[i] = _heads[cell];
                _heads[cell] = i;
            }
        }

        private static int Octave(float radius, float floor) =>
            Math.Clamp((int)MathF.Ceiling(MathF.Log2(MathF.Max(radius / floor, 1f))), 0, 31);

        private int GridOf(float radius) => radius <= _narrow ? 0 : 1;

        /// <summary>The reach of shape <paramref name="index"/>, from the blends binned so far.</summary>
        public float Reach(SdfShapeGpu[] shapes, float[] reaches, int index) => Reach(shapes, reaches, index, _unbounded);

        /// <summary>The reach of shape <paramref name="index"/>, from the binned blends after it and
        /// <paramref name="planes"/>, the largest reach of a blending plane after it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public float Reach(SdfShapeGpu[] shapes, float[] reaches, int index, float planes)
        {
            ref readonly var shape = ref shapes[index];
            var reach = MathF.Max(shape.Params.Z, planes);
            if (!_any) return reach;
            if (!(shape.Bounds.W < UnboundedRadius)) return MathF.Max(reach, _largestBounded);
            // Every reach is some shape's blend radius: none is larger than the largest.
            if (reach >= _smoothest) return reach;
            if (_whole) return ReachWhole(in shape, index, reach);
            var center = Center(in shape);
            for (var g = 0; g < Grids; g++)
            {
                var dims = _dims[g];
                if (dims.X == 0) continue;
                // The cells as far as a blend from this grid can reach this shape: within a cell of
                // it for a shape no wider than the grid's widest, since a cell spans the largest
                // blend reach and twice that; farther for a wider one.
                var far = new Vector3(Padded(RayMarginPerBlend * _smoothest + shape.Bounds.W + _widest[g]));
                var (lx, ly, lz) = Cell(g, center - far);
                var (hx, hy, hz) = Cell(g, center + far);
                for (var cz = lz; cz <= hz; cz++)
                for (var cy = ly; cy <= hy; cy++)
                for (var cx = lx; cx <= hx; cx++)
                {
                    var cell = _first[g] + cx + dims.X * (cy + dims.Y * cz);
                    if (_cellLargest[cell] <= reach) continue;
                    for (var later = _heads[cell]; later >= 0; later = _next[later])
                    {
                        if (later <= index) continue;
                        var carried = reaches[later];
                        if (carried <= reach) continue;
                        ref readonly var other = ref shapes[later];
                        // Within the margin of each other's bounds, compared squared.
                        var within = RayMarginPerBlend * carried + shape.Bounds.W + other.Bounds.W;
                        if ((Center(in other) - center).LengthSquared() <= within * within) reach = carried;
                    }
                }
            }
            return reach;
        }

        /// <summary><see cref="Reach(SdfShapeGpu[], float[], int, float)"/> over the shapes
        /// <see cref="BinWhole"/> laid out: the same cells, and in each the same later shapes, its first.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private float ReachWhole(in SdfShapeGpu shape, int index, float reach)
        {
            var center = Center(in shape);
            var entries = _entries;
            var starts = _cellStart;
            for (var g = 0; g < Grids; g++)
            {
                var dims = _dims[g];
                if (dims.X == 0) continue;
                var far = new Vector3(Padded(RayMarginPerBlend * _smoothest + shape.Bounds.W + _widest[g]));
                var (lx, ly, lz) = Cell(g, center - far);
                var (hx, hy, hz) = Cell(g, center + far);
                for (var cz = lz; cz <= hz; cz++)
                for (var cy = ly; cy <= hy; cy++)
                {
                    var row = _first[g] + dims.X * (cy + dims.Y * cz);
                    for (var cell = row + lx; cell <= row + hx; cell++)
                    {
                        if (_cellLargest[cell] <= reach) continue;
                        for (int e = starts[cell], end = starts[cell + 1]; e < end; e++)
                        {
                            ref readonly var later = ref entries[e];
                            if (later.Index <= index) break;
                            var carried = later.Reach;
                            if (carried <= reach) continue;
                            // Within the margin of each other's bounds, compared squared, as the lists compare it.
                            var sphere = later.Sphere;
                            var within = RayMarginPerBlend * carried + shape.Bounds.W + sphere.W;
                            if ((new Vector3(sphere.X, sphere.Y, sphere.Z) - center).LengthSquared() <= within * within) reach = carried;
                        }
                    }
                }
            }
            return reach;
        }

        /// <summary>Bins a blending shape for the shapes before it to find.</summary>
        public void Add(SdfShapeGpu[] shapes, float reach, int index)
        {
            if (!_any || !(shapes[index].Params.Z > 0f)) return;
            if (!(shapes[index].Bounds.W < UnboundedRadius))
            {
                // An unbounded blend reaches everything before it.
                _unbounded = MathF.Max(_unbounded, reach);
                return;
            }
            if (_whole)
            {
                _entries[_entryOf[index]].Reach = reach;
                var cell = _cellOf[index];
                _cellLargest[cell] = MathF.Max(_cellLargest[cell], reach);
            }
            else
            {
                Insert(shapes, index, Center(in shapes[index]), reach);
            }
            _largestBounded = MathF.Max(_largestBounded, reach);
        }

        /// <summary>Bins shape <paramref name="index"/>, one the grid bins, at <paramref name="center"/>.</summary>
        public void Insert(SdfShapeGpu[] shapes, int index, Vector3 center, float reach)
        {
            var cell = CellIndex(shapes[index].Bounds.W, center);
            _next[index] = _heads[cell];
            _heads[cell] = index;
            _cellLargest[cell] = MathF.Max(_cellLargest[cell], reach);
        }

        /// <summary>Moves binned shape <paramref name="index"/> from the cell of <paramref name="from"/>
        /// to that of <paramref name="to"/>.</summary>
        public void Move(SdfShapeGpu[] shapes, int index, Vector3 from, Vector3 to, float reach)
        {
            ref var link = ref _heads[CellIndex(shapes[index].Bounds.W, from)];
            while (link != index) link = ref _next[link];
            link = _next[index];
            Insert(shapes, index, to, reach);
        }

        /// <summary>Raises the largest reach of the cell binned shape <paramref name="index"/> lies in;
        /// a cell's largest stays an upper bound as shapes leave it or lower their reach.</summary>
        public void Raise(SdfShapeGpu[] shapes, int index, Vector3 center, float reach)
        {
            var cell = CellIndex(shapes[index].Bounds.W, center);
            _cellLargest[cell] = MathF.Max(_cellLargest[cell], reach);
        }

        /// <summary>Queues on <paramref name="field"/> every binned shape before blend
        /// <paramref name="index"/> whose reach the blend may have changed (<see cref="SdfField.Remark"/>),
        /// carrying <paramref name="lost"/> from <paramref name="from"/> before and <paramref name="gained"/>
        /// from <paramref name="to"/> now: by the test <see cref="Reach(SdfShapeGpu[], float[], int, float)"/>
        /// makes, the other way round.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Within(SdfField field, SdfShapeGpu[] shapes, int index, Vector3 from, float lost, Vector3 to, float gained)
        {
            var radius = shapes[index].Bounds.W;
            var reach = MathF.Max(lost, gained);
            for (var g = 0; g < Grids; g++)
            {
                if (_dims[g].X == 0) continue;
                var far = new Vector3(Padded(RayMarginPerBlend * reach + radius + _widest[g]));
                // The cells around both places at once where they overlap, else around each: a shape
                // looked at twice comes to the same answer.
                if (Vector3.Distance(from, to) <= far.X)
                {
                    WithinCells(field, shapes, g, Vector3.Min(from, to) - far, Vector3.Max(from, to) + far, index, from, lost, to, gained);
                }
                else
                {
                    WithinCells(field, shapes, g, from - far, from + far, index, from, lost, to, gained);
                    WithinCells(field, shapes, g, to - far, to + far, index, from, lost, to, gained);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void WithinCells(SdfField field, SdfShapeGpu[] shapes, int g, Vector3 low, Vector3 high, int index, Vector3 from, float lost, Vector3 to, float gained)
        {
            var (reaches, queued) = (field._reach, field._queued);
            var radius = shapes[index].Bounds.W;
            var dims = _dims[g];
            var (lx, ly, lz) = Cell(g, low);
            var (hx, hy, hz) = Cell(g, high);
            for (var cz = lz; cz <= hz; cz++)
            for (var cy = ly; cy <= hy; cy++)
            for (var cx = lx; cx <= hx; cx++)
            {
                for (var before = _heads[_first[g] + cx + dims.X * (cy + dims.Y * cz)]; before >= 0; before = _next[before])
                {
                    // A queued shape is found again anyway; a moved one is queued, so every other is where it was.
                    if (before >= index || queued[before]) continue;
                    var has = reaches[before];
                    var gains = gained > has;
                    var owes = field.MayOwe(before, has, lost);
                    if (!gains && !owes) continue;
                    ref readonly var shape = ref shapes[before];
                    var center = Center(in shape);
                    // As Reach computes it, operand for operand, so that it finds no fewer.
                    var now = RayMarginPerBlend * gained + shape.Bounds.W + radius;
                    var carries = (to - center).LengthSquared() <= now * now;
                    if (gains && carries)
                    {
                        field.Queue(before);
                        continue;
                    }
                    if (!owes) continue;
                    var was = RayMarginPerBlend * lost + shape.Bounds.W + radius;
                    // It no longer gets what it got, unless the blend carries it as much from where it is.
                    if ((from - center).LengthSquared() <= was * was && !(carries && gained >= lost)) field.Queue(before);
                }
            }
        }

        // A little past a distance, so that rounding in the distance tests never finds a shape past the cells looked through.
        private static float Padded(float distance) => distance * 1.001f + 1e-5f;

        private int CellIndex(float radius, Vector3 center)
        {
            var g = GridOf(radius);
            var (x, y, z) = Cell(g, center);
            return _first[g] + x + _dims[g].X * (y + _dims[g].Y * z);
        }

        // Clamped into the grid's array: its members' centers lie inside it, other shapes' may lie
        // outside, and the clamp keeps rounding at the far faces from stepping out. The cells within
        // reach of a shape outside still lie within the span of the clamped cell.
        private (int X, int Y, int Z) Cell(int g, Vector3 center)
        {
            var at = (center - _origin[g]) / _cell[g];
            var dims = _dims[g];
            return (Math.Clamp((int)at.X, 0, dims.X - 1), Math.Clamp((int)at.Y, 0, dims.Y - 1), Math.Clamp((int)at.Z, 0, dims.Z - 1));
        }

        private static Vector3 Center(in SdfShapeGpu shape) => new(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);
    }

    /// <summary>The signed distance from <paramref name="point"/> to the field's surface.</summary>
    public float Distance(Vector3 point)
    {
        var distance = SdfMath.Far;
        foreach (ref readonly var shape in Shapes)
        {
            var smoothness = shape.Params.Z;
            if (CanSkip(in shape, point, distance, smoothness)) continue;
            distance = SdfMath.Combine((SdfOperation)shape.Params.Y, distance, Evaluate(in shape, point), smoothness, out _);
        }
        foreach (ref readonly var instance in Instances) distance = UnionInstance(in instance, point, distance);
        return distance;
    }

    // An instance's group folds in the instance's space, skipping as the shader's run does, and the
    // result, scaled back to world units, unions hard with everything before it.

    private float UnionInstance(in SdfInstanceGpu instance, Vector3 point, float distance)
    {
        if (OutOfReach(in instance, point, distance)) return distance;
        var q = Vector3.Transform(point, instance.WorldToLocal);
        var scale = instance.Group.Z;
        var local = SdfMath.Far;
        foreach (ref readonly var shape in GroupOf(in instance))
        {
            var smoothness = shape.Params.Z;
            if (RunCanSkip(in shape, q, local, distance / scale)) continue;
            local = SdfMath.Combine((SdfOperation)shape.Params.Y, local, Evaluate(in shape, q), smoothness, out _);
        }
        return MathF.Min(distance, local * scale);
    }

    private float SampleInstance(in SdfInstanceGpu instance, Vector3 point, float distance, ref Vector4 albedoRoughness, ref Vector4 emissiveMetallic)
    {
        if (OutOfReach(in instance, point, distance)) return distance;
        var q = Vector3.Transform(point, instance.WorldToLocal);
        var scale = instance.Group.Z;
        var local = SdfMath.Far;
        var runAlbedoRoughness = Vector4.Zero;
        var runEmissiveMetallic = Vector4.Zero;
        foreach (ref readonly var shape in GroupOf(in instance))
        {
            if (RunCanSkip(in shape, q, local, distance / scale)) continue;
            local = CombineMaterial(in shape, q, local, ref runAlbedoRoughness, ref runEmissiveMetallic);
        }
        if (!(local * scale < distance)) return distance;
        albedoRoughness = runAlbedoRoughness;
        emissiveMetallic = runEmissiveMetallic;
        return local * scale;
    }

    private float GradientInstance(in SdfInstanceGpu instance, Vector3 point, float distance, ref Vector3 gradient)
    {
        if (OutOfReach(in instance, point, distance)) return distance;
        var q = Vector3.Transform(point, instance.WorldToLocal);
        var scale = instance.Group.Z;
        var local = SdfMath.Far;
        var runGradient = Vector3.UnitY;
        foreach (ref readonly var shape in GroupOf(in instance))
        {
            if (RunCanSkip(in shape, q, local, distance / scale)) continue;
            local = CombineGradient(in shape, q, local, ref runGradient);
        }
        if (!(local * scale < distance)) return distance;
        gradient = Vector3.TransformNormal(runGradient, Matrix4x4.Transpose(instance.WorldToLocal)) * scale;
        return local * scale;
    }

    /// <summary>Whether a union shape of an instance's group can change neither the group's fold so
    /// far, <paramref name="local"/>, nor the field outside it, <paramref name="outside"/> in the
    /// group's units (sdfField.slang, <c>sdfRunSkips</c>).</summary>
    /// <remarks>Past the outside field by the shape's blend radius is not enough: a shape too far
    /// to beat the scene can still blend into a later sibling that does. Past it by the shape's ray
    /// margin, which covers the blend of every later sibling that can carry the shape, it is, as
    /// far as the grid's own cells rely on that margin.</remarks>
    private static bool RunCanSkip(in SdfShapeGpu shape, Vector3 q, float local, float outside)
    {
        if ((SdfOperation)shape.Params.Y != SdfOperation.Union) return false;
        var center = new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);
        return (q - center).Length() - shape.Bounds.W >= MathF.Min(local + shape.Params.Z, outside + shape.Cull.X);
    }

    private ReadOnlySpan<SdfShapeGpu> GroupOf(in SdfInstanceGpu instance) =>
        _groupShapes.AsSpan((int)instance.Group.X, (int)instance.Group.Y);

    /// <summary>Whether the instance cannot come nearer than <paramref name="distance"/>: its group
    /// is empty, or the point lies farther from the sphere its shapes and blends reach within.</summary>
    private static bool OutOfReach(in SdfInstanceGpu instance, Vector3 point, float distance) =>
        (int)instance.Group.Y == 0
        || (point - new Vector3(instance.Bounds.X, instance.Bounds.Y, instance.Bounds.Z)).Length() - instance.Bounds.W >= distance;

    /// <summary>The signed distance and the blended material at <paramref name="point"/>.</summary>
    public float Sample(Vector3 point, out SdfMaterial material)
    {
        var distance = SdfMath.Far;
        var albedoRoughness = Vector4.Zero;
        var emissiveMetallic = Vector4.Zero;
        foreach (ref readonly var shape in Shapes)
        {
            if (CanSkip(in shape, point, distance, shape.Params.Z)) continue;
            distance = CombineMaterial(in shape, point, distance, ref albedoRoughness, ref emissiveMetallic);
        }
        foreach (ref readonly var instance in Instances)
            distance = SampleInstance(in instance, point, distance, ref albedoRoughness, ref emissiveMetallic);
        material = new SdfMaterial(
            new Vector3(albedoRoughness.X, albedoRoughness.Y, albedoRoughness.Z), albedoRoughness.W, emissiveMetallic.W,
            new Vector3(emissiveMetallic.X, emissiveMetallic.Y, emissiveMetallic.Z));
        return distance;
    }

    /// <summary>The field's unit gradient at <paramref name="point"/>, folded in closed form: the
    /// normal the renderer shades a surface hit with.</summary>
    /// <remarks>Each shape's gradient is mixed by the same factor that mixes its distance, which is
    /// exact for the polynomial blends: their correction term adds nothing to the gradient. Unlike
    /// <see cref="Normal"/> it is not filtered over a tap spacing, so at a hard edge it takes one
    /// side or the other.</remarks>
    public Vector3 Gradient(Vector3 point)
    {
        var distance = SdfMath.Far;
        var gradient = Vector3.UnitY;
        foreach (ref readonly var shape in Shapes)
        {
            if (CanSkip(in shape, point, distance, shape.Params.Z)) continue;
            distance = CombineGradient(in shape, point, distance, ref gradient);
        }
        foreach (ref readonly var instance in Instances) distance = GradientInstance(in instance, point, distance, ref gradient);
        var length = gradient.Length();
        return length > 0f ? gradient / length : Vector3.UnitY;
    }

    /// <summary>Folds a shape into the distance and blends its material in.</summary>
    private static float CombineMaterial(in SdfShapeGpu shape, Vector3 point, float distance, ref Vector4 albedoRoughness, ref Vector4 emissiveMetallic)
    {
        var combined = SdfMath.Combine((SdfOperation)shape.Params.Y, distance, Evaluate(in shape, point), shape.Params.Z, out var weight);
        albedoRoughness = albedoRoughness * (1f - weight) + shape.AlbedoRoughness * weight;
        emissiveMetallic = emissiveMetallic * (1f - weight) + shape.EmissiveMetallic * weight;
        return combined;
    }

    /// <summary>Folds a shape into the distance and mixes its gradient in.</summary>
    private static float CombineGradient(in SdfShapeGpu shape, Vector3 point, float distance, ref Vector3 gradient)
    {
        var smoothness = shape.Params.Z;
        var kind = (SdfShapeKind)shape.Params.X;
        var operation = (SdfOperation)shape.Params.Y;
        var local = Vector3.Transform(point, shape.WorldToLocal);
        var value = SdfMath.Primitive(kind, local, shape.Size) * shape.Params.W;
        // The transpose of WorldToLocal's linear part turns a local gradient back; it carries
        // 1 / scale, which the uniform scale undoes.
        var shapeGradient = Vector3.TransformNormal(SdfMath.PrimitiveGradient(kind, local, shape.Size), Matrix4x4.Transpose(shape.WorldToLocal)) * shape.Params.W;
        var combined = SdfMath.Combine(operation, distance, value, smoothness, out var weight);
        var toward = SdfMath.GradientWeight(operation, distance, value, smoothness, weight);
        gradient = Vector3.Lerp(gradient, operation == SdfOperation.Subtraction ? -shapeGradient : shapeGradient, toward);
        return combined;
    }

    /// <summary>The field's unit gradient at <paramref name="point"/>, from four tetrahedral taps.</summary>
    public Vector3 Normal(Vector3 point, float epsilon = 1e-3f)
    {
        var a = new Vector3(1f, -1f, -1f);
        var b = new Vector3(-1f, -1f, 1f);
        var c = new Vector3(-1f, 1f, -1f);
        var d = Vector3.One;
        var gradient = a * Distance(point + a * epsilon) + b * Distance(point + b * epsilon)
            + c * Distance(point + c * epsilon) + d * Distance(point + d * epsilon);
        var length = gradient.Length();
        return length > 0f ? gradient / length : Vector3.UnitY;
    }

    /// <summary>Sphere-traces a ray with the renderer's stepping and hit rule.</summary>
    /// <param name="direction">Unit length.</param>
    /// <param name="distance">Distance along the ray to the hit.</param>
    public bool TryRaycast(
        Vector3 origin, Vector3 direction, float maxDistance, out float distance,
        int maxSteps = 128, float surfaceEpsilon = 1e-3f)
    {
        var travelled = 0f;
        for (var step = 0; step < maxSteps; step++)
        {
            var toSurface = Distance(origin + direction * travelled);
            if (toSurface < surfaceEpsilon * (1f + travelled))
            {
                distance = travelled;
                return true;
            }
            travelled += toSurface;
            if (travelled > maxDistance) break;
        }
        distance = 0f;
        return false;
    }

    /// <summary>A union cannot change the result while the shape's bounding sphere is farther
    /// than the accumulated distance plus the blend radius.</summary>
    private static bool CanSkip(in SdfShapeGpu shape, Vector3 point, float distance, float smoothness)
    {
        if ((SdfOperation)shape.Params.Y != SdfOperation.Union) return false;
        var center = new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);
        return (point - center).Length() - shape.Bounds.W >= distance + smoothness;
    }

    private static float Evaluate(in SdfShapeGpu shape, Vector3 point)
    {
        var local = Vector3.Transform(point, shape.WorldToLocal);
        return SdfMath.Primitive((SdfShapeKind)shape.Params.X, local, shape.Size) * shape.Params.W;
    }

    private static SdfShapeGpu Pack(in SdfShape shape, int index)
    {
        var transform = shape.Transform;
        if (!TryInvertSimilarity(transform, out var inverse, out var scale))
        {
            throw new ArgumentException(
                $"SDF shape {index}: the transform must be a finite rotation, translation and uniform scale; " +
                "shear or non-uniform scale would no longer yield a distance.");
        }

        var size = shape.Size;
        if (!float.IsFinite(size.X) || !float.IsFinite(size.Y) || !float.IsFinite(size.Z) || !float.IsFinite(size.W))
            throw new ArgumentException($"SDF shape {index}: the size must be finite.");
        size = Vector4.Max(size, Vector4.Zero);
        float localRadius;
        switch (shape.Kind)
        {
            case SdfShapeKind.Sphere:
                size = new Vector4(size.X, 0f, 0f, 0f);
                localRadius = size.X;
                break;
            case SdfShapeKind.Box:
                size.W = MathF.Min(size.W, MathF.Min(size.X, MathF.Min(size.Y, size.Z)));
                localRadius = new Vector3(size.X, size.Y, size.Z).Length();
                break;
            case SdfShapeKind.Capsule:
                size = new Vector4(size.X, size.Y, 0f, 0f);
                localRadius = size.X + size.Y;
                break;
            case SdfShapeKind.Cylinder:
                size = new Vector4(size.X, size.Y, 0f, MathF.Min(size.W, MathF.Min(size.X, size.Y)));
                localRadius = new Vector2(size.X, size.Y).Length();
                break;
            case SdfShapeKind.Torus:
                size = new Vector4(size.X, size.Y, 0f, 0f);
                localRadius = size.X + size.Y;
                break;
            case SdfShapeKind.Plane:
                size = Vector4.Zero;
                localRadius = UnboundedRadius;
                break;
            case SdfShapeKind.RoundCone:
                size = new Vector4(size.X, size.Y, size.Z, 0f);
                // Otherwise one sphere holds the other and the tangent cone does not exist.
                if (!(MathF.Abs(size.X - size.Y) < 2f * size.Z))
                    throw new ArgumentException($"SDF shape {index}: a round cone's radii must differ by less than the distance between its spheres.");
                localRadius = size.Z + MathF.Max(size.X, size.Y);
                break;
            case SdfShapeKind.RevolvedRectangle:
                size.W = MathF.Min(size.W, MathF.Min(size.Y, size.Z));
                localRadius = new Vector2(size.X + size.Y, size.Z).Length();
                break;
            default:
                throw new ArgumentException($"SDF shape {index}: unknown kind {shape.Kind}.");
        }
        if (shape.Operation > SdfOperation.Intersection)
            throw new ArgumentException($"SDF shape {index}: unknown operation {shape.Operation}.");

        var material = shape.Material;
        var smoothness = float.IsFinite(shape.Smoothness) ? MathF.Max(shape.Smoothness, 0f) : 0f;
        // Padded so rounding in the bound can never exceed the shape's true distance.
        var worldRadius = MathF.Min(localRadius * scale * 1.001f + 1e-4f, UnboundedRadius);
        return new SdfShapeGpu
        {
            WorldToLocal = inverse,
            Size = size,
            Params = new Vector4((float)shape.Kind, (float)shape.Operation, smoothness, scale),
            Bounds = new Vector4(transform.Translation, worldRadius),
            AlbedoRoughness = new Vector4(
                Vector3.Clamp(Finite(material.Albedo), Vector3.Zero, Vector3.One),
                float.IsFinite(material.Roughness) ? Math.Clamp(material.Roughness, MinRoughness, 1f) : 1f),
            EmissiveMetallic = new Vector4(
                Vector3.Max(Finite(material.Emissive), Vector3.Zero),
                float.IsFinite(material.Metallic) ? Math.Clamp(material.Metallic, 0f, 1f) : 0f),
        };
    }

    /// <summary>Inverts a finite rotation, translation and uniform scale, and gives the scale;
    /// false for any other transform, under which a distance would no longer be one.</summary>
    internal static bool TryInvertSimilarity(in Matrix4x4 transform, out Matrix4x4 inverse, out float scale)
    {
        var x = new Vector3(transform.M11, transform.M12, transform.M13);
        var y = new Vector3(transform.M21, transform.M22, transform.M23);
        var z = new Vector3(transform.M31, transform.M32, transform.M33);
        scale = x.Length();
        var skew = SimilarityTolerance * scale * scale;
        inverse = default;
        return SdfMath.IsFinite(transform) && transform.M14 == 0f && transform.M24 == 0f && transform.M34 == 0f && transform.M44 == 1f
            && scale > 0f
            && MathF.Abs(y.Length() - scale) <= SimilarityTolerance * scale
            && MathF.Abs(z.Length() - scale) <= SimilarityTolerance * scale
            && MathF.Abs(Vector3.Dot(x, y)) <= skew && MathF.Abs(Vector3.Dot(y, z)) <= skew && MathF.Abs(Vector3.Dot(z, x)) <= skew
            && Matrix4x4.Invert(transform, out inverse) && SdfMath.IsFinite(inverse);
    }

    /// <summary>Blend radii a ray must clear a shape's bounds by before the shape cannot reach it.</summary>
    /// <remarks>A blend of radius k lowers the field by at most k/4 and acts only while its two
    /// distances are within k. At 2.5 k a shape is too far to blend onto a surface directly, and
    /// too far for one later shape to bridge the gap. Longer chains of blends can still carry a
    /// trace of it: under a thousandth of k in the stress test that guards this constant, where
    /// half this margin moves surfaces by a hundredth.</remarks>
    internal const float RayMarginPerBlend = 2.5f;

    /// <summary>Large enough that a plane is never skipped, small enough to stay finite in the shader.</summary>
    private const float UnboundedRadius = 1e30f;

    /// <summary>Keeps the GGX lobe's denominator away from zero.</summary>
    private const float MinRoughness = 0.03f;

    private static Vector3 Finite(Vector3 value) => new(
        float.IsFinite(value.X) ? value.X : 0f, float.IsFinite(value.Y) ? value.Y : 0f, float.IsFinite(value.Z) ? value.Z : 0f);
}
