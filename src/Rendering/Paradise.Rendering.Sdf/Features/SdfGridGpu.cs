using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>What a frame that planned the GPU grid did with it: patched it, left it, or built it, and why.</summary>
internal enum SdfGridUpdate
{
    /// <summary>Patched where items moved.</summary>
    Patched,
    /// <summary>Left as it was: the plan moved no item.</summary>
    Unmoved,
    /// <summary>Nothing bounded: no cells to build.</summary>
    Empty,
    /// <summary>Built: the plan did not follow the last, as a new scene's or one packed whole does not.</summary>
    Repacked,
    /// <summary>Built: the last grid kept no whole lists, or its build was never recorded.</summary>
    NoLists,
    /// <summary>Built: an instance changed group, scale or, with an intersection, bounds.</summary>
    Groups,
    /// <summary>Built: a shape every list keeps changed.</summary>
    KeptShape,
    /// <summary>Built: the grid's box or cells changed.</summary>
    Cells,
    /// <summary>Built: the items, or where the lists start, changed.</summary>
    Items,
    /// <summary>Built: a buffer the patch writes grew.</summary>
    Buffers,
    /// <summary>Built: more than a patch takes moved.</summary>
    TooMuch,
}

/// <summary>Builds a scene's grid of shape lists on the GPU (Shaders/sdfGridBuild.slang), so a scene
/// that changes every frame no longer waits on the CPU to bin it: the CPU chooses the grid, writes
/// its header and kept list and uploads the bounded items (<see cref="SdfGrid.PlanGpu"/>); one
/// compute pass, before every pass that reads the grid, writes the rest.</summary>
/// <remarks>
/// <para>A scene that moves in part keeps every cell's whole list beside its pruned one, and its
/// frames patch the grid rather than build it: only the cells the moved items reached or reach are
/// listed and pruned again, each list entry for entry as a build would make it, so the frame draws
/// what a build would have drawn.</para>
/// <para>A patch needs the grid it changes: the same cells, kept shapes and items, buffers that did
/// not grow, and the last build or patch recorded. A frame that changes the grid's cells, moves a
/// shape every list keeps, or moves more than <see cref="MostPatched"/> of the items builds it. A
/// plan that follows the last keeps the grid's box and cell width while it can, so items that walk
/// or whose blend margins change are patched (<see cref="SdfGrid.PlanGpu"/>).</para>
/// </remarks>
internal sealed class SdfGridGpu : IDisposable
{
    private enum Step
    {
        PlaceInstances, ClearStamps, ClearCells, CountItems, ScanLocal, ScanBlocks, ScanAdd, ScatterItems, FinishCells,
        DistanceX, DistanceY, DistanceZ, EmptyClearance, PruneCells,
        PatchBegin, PatchMove, PatchMark, PatchCount, PatchAlloc, PatchScatter, PatchFinish,
        PatchListed, PatchDistanceX, PatchDistanceY, PatchDistanceZ, PatchClearance,
    }

    private static readonly string[] s_entries =
    [
        "placeInstances", "clearStamps", "clearCells", "countItems", "scanLocal", "scanBlocks", "scanAdd", "scatterItems", "finishCells",
        "distanceX", "distanceY", "distanceZ", "emptyClearance", "pruneCells",
        "patchBegin", "patchMove", "patchMark", "patchCount", "patchAlloc", "patchScatter", "patchFinish",
        "patchListed", "patchDistanceX", "patchDistanceY", "patchDistanceZ", "patchClearance",
    ];

    /// <summary>Room a listed cell's slot leaves for its list to grow in a patch.</summary>
    internal const int Slack = 4;

    /// <summary>The share of the items past which a frame builds the grid rather than patching it.</summary>
    private const int MostPatched = 8;

    /// <summary>The arena past the lists, as a share of them: cells whose lists outgrow their slots,
    /// and cells newly listed, take slots there until it runs out and a build starts it over.</summary>
    private const int ArenaShare = 4;

    private const int MinArena = 1 << 16;
    private const int MinRoom = 1 << 16;

    /// <summary>Uints a moved item takes in the scratch buffer (the shader's <c>SDF_MOVE_UINTS</c>).</summary>
    private const int MoveUints = 12;

    /// <summary>Counters past the cells in the atomics buffer.</summary>
    private const int Globals = 16;

    private readonly IRenderer _renderer;
    private readonly ComputePipelineHandle[] _pipelines;
    private readonly BindGroupLayoutDesc _layout;
    private readonly BufferHandle _params;
    private readonly SdfSceneData.GrowingBuffer<SdfGridItemGpu> _items;
    private readonly SdfSceneData.GrowingBuffer<uint> _atomics;
    private readonly SdfSceneData.GrowingBuffer<uint> _scratch;
    private readonly SdfSceneData.GrowingBuffer<uint> _lists;
    private SdfGridItemGpu[] _staged = [];
    private SdfGridBuildParamsGpu _current;

    public SdfGridGpu(IRenderer renderer)
    {
        _renderer = renderer;
        var program = SdfContext.LoadProgram("Shaders.sdfGridBuild");
        SdfUniformLayout.ValidateGridBuild(program);
        _layout = SdfContext.FindGroup(program, 0);
        _pipelines = new ComputePipelineHandle[s_entries.Length];
        for (var i = 0; i < s_entries.Length; i++) _pipelines[i] = renderer.CreateComputePipeline(program, s_entries[i]);
        _params = renderer.CreateBuffer(new BufferDesc("SdfGridBuildParams", (ulong)Unsafe.SizeOf<SdfGridBuildParamsGpu>(),
            BufferUsage.Uniform | BufferUsage.CopyDst));
        _items = new SdfSceneData.GrowingBuffer<SdfGridItemGpu>(renderer, "SdfGridItems", 1024);
        // CopySrc so that tests can read the cells' counts and a patch's counters back.
        _atomics = new SdfSceneData.GrowingBuffer<uint>(renderer, "SdfGridAtomics", 1024, BufferUsage.CopySrc);
        _scratch = new SdfSceneData.GrowingBuffer<uint>(renderer, "SdfGridScratch", 2048);
        // CopySrc so that tests can read the whole lists back.
        _lists = new SdfSceneData.GrowingBuffer<uint>(renderer, "SdfGridLists", 64, BufferUsage.CopySrc);
    }

    /// <summary>Whether a build waits for the next frame's pass: set by <see cref="Prepare"/>,
    /// cleared once a frame that recorded the pass is submitted, so one that never records it, or is dropped, leaves it
    /// for the next.</summary>
    public bool Pending { get; private set; }

    private bool _recorded;

    /// <summary>Whether the last <see cref="Prepare"/> patched the grid rather than building it.</summary>
    internal bool Patched { get; private set; }

    /// <summary>What the last <see cref="Prepare"/> did with the grid.</summary>
    internal SdfGridUpdate LastUpdate { get; private set; }

    private readonly long[] _updates = new long[Enum.GetValues<SdfGridUpdate>().Length];

    /// <summary>How many times <see cref="Prepare"/> did <paramref name="update"/>, for tests and the benchmark.</summary>
    internal long Updates(SdfGridUpdate update) => _updates[(int)update];

    /// <summary>The whole lists a scene that moves in part keeps beside the pruned ones, for tests.</summary>
    internal BufferHandle ListBuffer => _lists.Handle;
    internal ulong ListBytes => _lists.Bytes;

    /// <summary>Each cell's count of items, then from four times the cells on a patch's counters,
    /// for tests: the fourth of those is 1 where the last patch's arena ran out.</summary>
    internal BufferHandle CountBuffer => _atomics.Handle;

    /// <summary>Builds keep the whole lists even for a scene that has not moved in part, for tests.</summary>
    internal bool AlwaysKeepsLists { get; set; }

    /// <summary>Whether the grid built or patched last keeps its whole lists in <see cref="ListBuffer"/>.</summary>
    internal bool KeepsLists => _current.KeepsLists != 0;

    /// <summary>The arena's size in uints, in place of the share of the lists, for tests.</summary>
    internal int? ArenaOverride { get; set; }

    private uint[] _firsts = [];
    private int _stagedItems = -1;
    private int _firstsAt = -1;
    private int _firstsCount = -1;
    // Whether the GPU's items are those staged: a patch writes the moved ones itself, once recorded.
    private bool _itemsCurrent = true;
    private uint _stamp;
    private uint[] _moves = [];

    /// <summary>What the last build that kept the whole lists laid out, for patches to follow it.</summary>
    private readonly record struct Layout(
        Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims, int Items, int SceneItems, int KeptStart, int PoolStart,
        int SceneShapes, int Instances, int ArenaStart, int ArenaEnd, int PatchAt, int Room,
        BufferHandle Grid, BufferHandle Lists, BufferHandle Atomics, BufferHandle Scratch, BufferHandle ItemBuffer);

    private Layout? _built;

    /// <summary>Stages a build, or a patch, of the grid <paramref name="grid"/> planned over
    /// <paramref name="field"/>'s scene items and instances, whose shapes the GPU places; reserves
    /// <paramref name="gridBuffer"/> for it and uploads the header and kept list.</summary>
    public void Prepare(SdfGrid grid, in SdfGrid.GpuPlan plan, SdfField field, SdfSceneData.GrowingBuffer<uint> gridBuffer)
    {
        if (plan.Items == 0 || plan.Cells == 0)
        {
            gridBuffer.Reserve(plan.Capacity);
            UploadHeader(grid, plan, gridBuffer);
            (Pending, Patched, _built) = (false, false, null);
            Count(SdfGridUpdate.Empty);
            return;
        }
        var update = TryPatch(grid, plan, field, gridBuffer);
        Patched = update is SdfGridUpdate.Patched or SdfGridUpdate.Unmoved;
        if (!Patched) Build(grid, plan, field, gridBuffer);
        Count(update);
    }

    private void Count(SdfGridUpdate update)
    {
        LastUpdate = update;
        _updates[(int)update]++;
    }

    /// <summary>The header and the kept list; the GPU writes the records and lists between and after.</summary>
    private void UploadHeader(SdfGrid grid, in SdfGrid.GpuPlan plan, SdfSceneData.GrowingBuffer<uint> gridBuffer)
    {
        var data = grid.Data;
        _renderer.UpdateBuffer(gridBuffer.Handle, 0, data[..SdfGrid.HeaderUints]);
        if (data.Length > plan.KeptStart) _renderer.UpdateBuffer(gridBuffer.Handle, (ulong)plan.KeptStart * sizeof(uint), data[plan.KeptStart..]);
    }

    private void Build(SdfGrid grid, in SdfGrid.GpuPlan plan, SdfField field, SdfSceneData.GrowingBuffer<uint> gridBuffer)
    {
        var (instances, instanceCount) = (field.PackedInstances, field.InstanceCount);
        // A scene that moves in part keeps its whole lists, so that its next frames can patch them;
        // its slots' slack and the arena take what room the binding leaves past the lists.
        var (keepsLists, slack, arenaStart, arenaEnd) = (false, 0, (long)plan.Capacity, (long)plan.Capacity);
        if (grid.Followed || AlwaysKeepsLists)
        {
            var left = (long)SdfGrid.MaxUints - plan.Capacity;
            slack = (int)Math.Min(Slack, left / 2 / Math.Max(1, plan.Listed));
            arenaStart = plan.Capacity + (long)plan.Listed * slack;
            arenaEnd = Math.Min(SdfGrid.MaxUints, arenaStart + (ArenaOverride ?? Math.Max(MinArena, (plan.Capacity - plan.PoolStart) / ArenaShare)));
            keepsLists = arenaEnd - arenaStart >= (ArenaOverride ?? MinArena);
            if (!keepsLists) (slack, arenaStart, arenaEnd) = (0, plan.Capacity, plan.Capacity);
        }
        gridBuffer.Reserve((int)arenaEnd);
        UploadHeader(grid, plan, gridBuffer);
        if (keepsLists) _lists.Reserve((int)arenaEnd);

        var items = _items.Handle;
        _items.Reserve(plan.Items);
        // The GPU writes the instances' items after the scene's, which stay as uploaded: after a plan
        // that followed the last, only the moved ones are uploaded again.
        if (grid.Followed && _itemsCurrent && _items.Handle == items && _stagedItems == plan.SceneItems)
        {
            foreach (var i in grid.MovedItems) _staged[i] = grid.Item(i);
            _items.Upload(_staged.AsSpan(0, plan.SceneItems), grid.MovedItems);
        }
        else
        {
            if (_staged.Length < plan.SceneItems) _staged = new SdfGridItemGpu[Math.Max(plan.SceneItems, _staged.Length * 2)];
            grid.CopyItems(_staged);
            _items.Upload(_staged.AsSpan(0, plan.SceneItems));
            _stagedItems = plan.SceneItems;
        }
        _itemsCurrent = true;
        _atomics.Reserve(4 * plan.Cells + Globals);
        // Per cell its slot's start, two distance arrays and its slot's size, then the block sums;
        // then where each instance's shapes start among the placed items, which change only with the
        // instances' groups; then the stamps of the scene's shapes and instances, and a patch's room.
        var firstsAt = 4 * plan.Cells + 1024;
        var stampsAt = firstsAt + instanceCount + 1;
        var patchAt = stampsAt + field.Count + instanceCount;
        // Room for twice what this frame's change would need, for the patches that follow it.
        var room = 0;
        if (keepsLists)
        {
            var (moves, reached, staged) = grid.Followed ? MoveBounds(grid, plan, field) : (0, 0L, 0L);
            room = (int)Math.Min(SdfGrid.MaxUints - patchAt, Math.Max(MinRoom, 2 * (reached + staged + (long)MoveUints * moves)));
        }
        var scratch = _scratch.Handle;
        _scratch.Reserve(patchAt + room);
        if (!(grid.KeptGroups && _scratch.Handle == scratch && _firstsAt == firstsAt && _firstsCount == instanceCount))
        {
            if (_firsts.Length < instanceCount + 1) _firsts = new uint[Math.Max(instanceCount + 1, _firsts.Length * 2)];
            for (var k = 0; k < instanceCount; k++) _firsts[k + 1] = _firsts[k] + (uint)instances[k].Group.Y;
            if (instanceCount > 0) _renderer.UpdateBuffer(_scratch.Handle, (ulong)firstsAt * sizeof(uint), _firsts.AsSpan(0, instanceCount));
            (_firstsAt, _firstsCount) = (firstsAt, instanceCount);
        }
        var (dims, origin) = (grid.Dims, grid.Origin);
        _current = new SdfGridBuildParamsGpu
        {
            Dims = new UInt3((uint)dims.X, (uint)dims.Y, (uint)dims.Z),
            Cells = (uint)plan.Cells,
            Origin = new Vector4(origin, grid.Cell),
            Sizes = new Vector4(grid.Guard, 0f, 0f, 0f),
            Items = (uint)plan.Items,
            Kept = (uint)(plan.PoolStart - plan.KeptStart),
            KeptStart = (uint)plan.KeptStart,
            PoolStart = (uint)plan.PoolStart,
            Instances = (uint)instanceCount,
            SceneItems = (uint)plan.SceneItems,
            FirstsAt = (uint)firstsAt,
            KeepsLists = keepsLists ? 1u : 0u,
            Slack = (uint)slack,
            ArenaStart = (uint)arenaStart,
            ArenaEnd = (uint)arenaEnd,
            StampsAt = (uint)stampsAt,
            SceneShapes = (uint)field.Count,
        };
        _renderer.UpdateBuffer(_params, 0, MemoryMarshal.CreateReadOnlySpan(ref _current, 1));
        _built = keepsLists
            ? new Layout(origin, grid.Cell, grid.Guard, dims, plan.Items, plan.SceneItems, plan.KeptStart, plan.PoolStart, field.Count, instanceCount,
                (int)arenaStart, (int)arenaEnd, patchAt, room, gridBuffer.Handle, _lists.Handle, _atomics.Handle, _scratch.Handle, _items.Handle)
            : null;
        Pending = true;
    }

    /// <summary>Stages a patch of the grid the last build laid out, if this frame's change allows one:
    /// <see cref="SdfGridUpdate.Patched"/> or <see cref="SdfGridUpdate.Unmoved"/>, or why it does not.</summary>
    private SdfGridUpdate TryPatch(SdfGrid grid, in SdfGrid.GpuPlan plan, SdfField field, SdfSceneData.GrowingBuffer<uint> gridBuffer)
    {
        if (!grid.Followed) return SdfGridUpdate.Repacked;
        if (_built is not { } built || Pending) return SdfGridUpdate.NoLists;
        if (!grid.KeptGroups) return SdfGridUpdate.Groups;
        if (grid.MovedKept) return SdfGridUpdate.KeptShape;
        if (built.Origin != grid.Origin || built.Cell != grid.Cell || built.Guard != grid.Guard || built.Dims != grid.Dims) return SdfGridUpdate.Cells;
        if (built.Items != plan.Items || built.SceneItems != plan.SceneItems || built.KeptStart != plan.KeptStart || built.PoolStart != plan.PoolStart
            || built.SceneShapes != field.Count || built.Instances != field.InstanceCount) return SdfGridUpdate.Items;
        if (built.Grid != gridBuffer.Handle || built.Lists != _lists.Handle || built.Atomics != _atomics.Handle
            || built.Scratch != _scratch.Handle || built.ItemBuffer != _items.Handle || _stagedItems != plan.SceneItems) return SdfGridUpdate.Buffers;
        var (moves, reached, staged) = MoveBounds(grid, plan, field);
        if (moves == 0) return SdfGridUpdate.Unmoved;
        if (moves > plan.Items / MostPatched || reached + staged + (long)MoveUints * moves > built.Room) return SdfGridUpdate.TooMuch;

        // Each moved item: its new sphere (the GPU places an instance's), the old one the GPU notes,
        // its item, its entry and whether it blends.
        if (_moves.Length < MoveUints * moves) _moves = new uint[Math.Max(MoveUints * moves, _moves.Length * 2)];
        var at = 0;
        foreach (var i in grid.MovedItems)
        {
            var item = grid.Item(i);
            _staged[i] = item;
            WriteMove(at, i, item.Sphere, item.Entry, item.Blends);
            at += MoveUints;
        }
        var instances = field.PackedInstances;
        foreach (var k in field.ChangedInstances)
        {
            var (first, shapes) = ((int)_firsts[k], (int)instances[k].Group.Y);
            for (var s = 0; s < shapes; s++)
            {
                WriteMove(at, plan.SceneItems + first + s, default, SdfGrid.InstanceEntry(k, s), 0u);
                at += MoveUints;
            }
        }
        var reachedAt = built.PatchAt;
        var stagedAt = reachedAt + (int)reached;
        var movesAt = stagedAt + (int)staged;
        _renderer.UpdateBuffer(_scratch.Handle, (ulong)movesAt * sizeof(uint), _moves.AsSpan(0, at));
        // The header is the same; only the patch's own parameters change.
        _current.Moves = (uint)moves;
        _current.MovesAt = (uint)movesAt;
        _current.ReachBound = (uint)reached;
        _current.Stamp = ++_stamp;
        _current.ReachedAt = (uint)reachedAt;
        _current.StagedAt = (uint)stagedAt;
        _current.StageBound = (uint)staged;
        _renderer.UpdateBuffer(_params, 0, MemoryMarshal.CreateReadOnlySpan(ref _current, 1));
        _itemsCurrent = false;
        Pending = true;
        return SdfGridUpdate.Patched;
    }

    private void WriteMove(int at, int item, Vector4 sphere, uint entry, uint blends)
    {
        var moves = _moves;
        moves[at] = BitConverter.SingleToUInt32Bits(sphere.X);
        moves[at + 1] = BitConverter.SingleToUInt32Bits(sphere.Y);
        moves[at + 2] = BitConverter.SingleToUInt32Bits(sphere.Z);
        moves[at + 3] = BitConverter.SingleToUInt32Bits(sphere.W);
        moves[at + 4] = moves[at + 5] = moves[at + 6] = moves[at + 7] = 0u;
        moves[at + 8] = (uint)item;
        moves[at + 9] = entry;
        moves[at + 10] = blends;
        moves[at + 11] = 0u;
    }

    /// <summary>This frame's moved items, the cells they reached and reach at most (each counted once
    /// for where it was and once for where it is), and the entries they stage at most.</summary>
    /// <remarks>An item's box of cells spans at most floor(2 reach / cell) + 2 cells an axis, wherever
    /// it lies; a moved scene item is bounded with the larger of its radii, an instance's shapes keep
    /// theirs in a patch.</remarks>
    private (int Moves, long Reached, long Staged) MoveBounds(SdfGrid grid, in SdfGrid.GpuPlan plan, SdfField field)
    {
        var (cell, guard, dims) = (grid.Cell, grid.Guard, grid.Dims);
        long Box(float radius)
        {
            var span = 2f * (radius + guard) / cell * 1.0001f + 1e-3f;
            var axis = span < 1e9f ? (long)span + 2 : long.MaxValue / 4;
            return Math.Min(axis, dims.X) * Math.Min(axis, dims.Y) * Math.Min(axis, dims.Z);
        }
        long staged = 0, reached = 0;
        var moves = 0;
        foreach (var i in grid.MovedItems)
        {
            var radius = grid.Item(i).Sphere.W;
            var before = i < _stagedItems ? _staged[i].Sphere.W : radius;
            staged += Box(radius);
            reached += Box(radius) + Box(MathF.Max(radius, before));
            moves++;
        }
        var (instances, groupShapes) = (field.PackedInstances, field.PackedGroupShapes);
        foreach (var k in field.ChangedInstances)
        {
            ref readonly var instance = ref instances[k];
            var (first, shapes, scale, whole) = ((int)instance.Group.X, (int)instance.Group.Y, instance.Group.Z, instance.Group.W > 0.5f);
            for (var s = 0; s < shapes; s++)
            {
                var box = Box(SdfGrid.InstanceShapeRadius(in groupShapes[first + s], in instance, scale, whole));
                staged += box;
                reached += 2 * box;
            }
            moves += shapes;
        }
        return (moves, Math.Min(reached, plan.Cells), staged);
    }

    /// <summary>Adds the build's pass to the frame, if one is pending, writing <paramref name="grid"/>.</summary>
    public void Declare(FrameGraph graph, BufferHandle grid, ulong gridBytes, SdfSceneData scene)
    {
        if (!Pending) return;
        graph.AddComputePass("Sdf.GridBuild", RenderPassEvent.BeforeShadows)
            // It writes a buffer the field passes bind untracked; they all come after it.
            .NeverCull()
            .BindGroup(0, "SdfGridBuild", _layout,
            [
                GraphBinding.Buffer(0, _params, 0, (ulong)Unsafe.SizeOf<SdfGridBuildParamsGpu>()),
                GraphBinding.Buffer(1, _items.Handle, 0, _items.Bytes),
                GraphBinding.Buffer(2, grid, 0, gridBytes),
                GraphBinding.Buffer(3, _atomics.Handle, 0, _atomics.Bytes),
                GraphBinding.Buffer(4, _scratch.Handle, 0, _scratch.Bytes),
                // What the pruning evaluates at each cell's center.
                GraphBinding.Buffer(5, scene.ShapeBuffer, 0, scene.ShapeBytes),
                GraphBinding.Buffer(6, scene.InstanceBuffer, 0, scene.InstanceBytes),
                GraphBinding.Buffer(7, scene.GroupShapeBuffer, 0, scene.GroupShapeBytes),
                GraphBinding.Buffer(8, _lists.Handle, 0, _lists.Bytes),
            ])
            .Record(this, Record);
    }

    /// <summary>Groups a dispatch has at most along x (the shader's <c>SDF_MOST_GROUPS</c>).</summary>
    private const uint MostGroups = 65535;

    private static uint Groups(long count, uint size) => (uint)Math.Max(1L, (count + size - 1L) / size);

    private static readonly Step[] s_build =
    [
        Step.PlaceInstances, Step.ClearStamps, Step.ClearCells, Step.CountItems, Step.ScanLocal, Step.ScanBlocks, Step.ScanAdd, Step.ScatterItems, Step.FinishCells,
        Step.DistanceX, Step.DistanceY, Step.DistanceZ, Step.EmptyClearance, Step.PruneCells,
    ];

    /// <summary>A patch, then the build's passes in case its arena runs out (they return at once
    /// otherwise), then the empty cells' clearance where a cell turned empty or listed, or the build ran.</summary>
    private static readonly Step[] s_patch =
    [
        Step.PatchBegin, Step.PatchMove, Step.PatchMark, Step.PatchCount, Step.PatchAlloc, Step.PatchScatter, Step.PatchFinish,
        Step.ClearCells, Step.CountItems, Step.ScanLocal, Step.ScanBlocks, Step.ScanAdd, Step.ScatterItems, Step.FinishCells, Step.PruneCells,
        Step.PatchListed, Step.PatchDistanceX, Step.PatchDistanceY, Step.PatchDistanceZ, Step.PatchClearance,
    ];

    private uint Groups(Step step)
    {
        var p = _current;
        return step switch
        {
            Step.PlaceInstances => Groups(p.Instances, 64u),
            Step.ClearStamps => Groups(p.SceneShapes + (long)p.Instances, 256u),
            Step.CountItems or Step.ScatterItems => Groups(p.Items, 256u),
            Step.ScanLocal => Groups(p.Cells, 1024u),
            Step.ScanBlocks or Step.PatchBegin => 1u,
            Step.PatchMove => Groups(p.Moves, 64u),
            // A group an item, which shares out its box of cells.
            Step.PatchMark or Step.PatchCount or Step.PatchScatter => Math.Min(p.Moves, MostGroups),
            Step.PatchAlloc or Step.PatchFinish => Groups(p.ReachBound, 64u),
            _ => Groups(p.Cells, 256u),
        };
    }

    private void Dispatch(ref PassRecording pass, Step step)
    {
        pass.Encoder.SetComputePipeline(_pipelines[(int)step]);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand(Groups(step), 1, 1));
    }

    private static void Record(SdfGridGpu self, ref PassRecording pass, int _)
    {
        var patches = self._current.Moves != 0;
        foreach (var step in patches ? s_patch : s_build)
        {
            // Only a build that keeps the whole lists stamps for its patches.
            if (step == Step.ClearStamps && self._current.KeepsLists == 0) continue;
            self.Dispatch(ref pass, step);
        }
        self._recorded = true;
    }

    /// <summary>Settles the pending build once the GPU runs it; a dropped frame ran nothing, and the next declares it again.</summary>
    public void EndFrame(bool submitted)
    {
        if (_recorded && submitted)
        {
            _itemsCurrent = true;
            Pending = false;
        }
        _recorded = false;
    }

    public void Dispose()
    {
        foreach (var pipeline in _pipelines) _renderer.DestroyComputePipeline(pipeline);
        _renderer.DestroyBuffer(_params);
        _items.Dispose();
        _atomics.Dispose();
        _scratch.Dispose();
        _lists.Dispose();
    }
}
