using System.Runtime.CompilerServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>Builds a scene's grid of shape lists on the GPU (Shaders/sdfGridBuild.slang), so a scene
/// that changes every frame no longer waits on the CPU to bin it: the CPU chooses the grid, writes
/// its header and kept list and uploads the bounded items (<see cref="SdfGrid.PlanGpu"/>); one
/// compute pass, before every pass that reads the grid, writes the rest.</summary>
internal sealed class SdfGridGpu : IDisposable
{
    private static readonly string[] s_entries =
    [
        "placeInstances", "clearCells", "countItems", "scanLocal", "scanBlocks", "scanAdd", "scatterItems", "finishCells",
        "distanceX", "distanceY", "distanceZ", "emptyClearance", "pruneCells",
    ];

    private readonly IRenderer _renderer;
    private readonly ComputePipelineHandle[] _pipelines;
    private readonly BindGroupLayoutDesc _layout;
    private readonly BufferHandle _params;
    private readonly SdfSceneData.GrowingBuffer<SdfGridItemGpu> _items;
    private readonly SdfSceneData.GrowingBuffer<uint> _atomics;
    private readonly SdfSceneData.GrowingBuffer<uint> _scratch;
    private SdfGridItemGpu[] _staged = [];
    private SdfGridBuildParamsGpu _current;

    public SdfGridGpu(IRenderer renderer)
    {
        _renderer = renderer;
        var program = SdfContext.LoadProgram("Shaders.sdfGridBuild");
        _layout = SdfContext.FindGroup(program, 0);
        _pipelines = new ComputePipelineHandle[s_entries.Length];
        for (var i = 0; i < s_entries.Length; i++) _pipelines[i] = renderer.CreateComputePipeline(program, s_entries[i]);
        _params = renderer.CreateBuffer(new BufferDesc("SdfGridBuildParams", (ulong)Unsafe.SizeOf<SdfGridBuildParamsGpu>(),
            BufferUsage.Uniform | BufferUsage.CopyDst));
        _items = new SdfSceneData.GrowingBuffer<SdfGridItemGpu>(renderer, "SdfGridItems", 1024);
        _atomics = new SdfSceneData.GrowingBuffer<uint>(renderer, "SdfGridAtomics", 1024);
        _scratch = new SdfSceneData.GrowingBuffer<uint>(renderer, "SdfGridScratch", 2048);
    }

    /// <summary>Whether a build waits for the next frame's pass: set by <see cref="Prepare"/>,
    /// cleared once a frame records the pass, so a frame that never records it leaves it for the next.</summary>
    public bool Pending { get; private set; }

    private uint[] _firsts = [];
    private int _stagedItems = -1;
    private int _firstsAt = -1;
    private int _firstsCount = -1;

    /// <summary>Stages a build of the grid <paramref name="grid"/> planned, over the scene's items and
    /// the shapes of the first <paramref name="instanceCount"/> of <paramref name="instances"/>, which
    /// the GPU places.</summary>
    public void Prepare(SdfGrid grid, in SdfGrid.GpuPlan plan, SdfInstanceGpu[] instances, int instanceCount)
    {
        if (plan.Items == 0 || plan.Cells == 0)
        {
            Pending = false;
            return;
        }
        var items = _items.Handle;
        _items.Reserve(plan.Items);
        // The GPU writes the instances' items after the scene's, which stay as uploaded: after a plan
        // that followed the last, only the moved ones are uploaded again.
        if (grid.Followed && _items.Handle == items && _stagedItems == plan.SceneItems)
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
        _atomics.Reserve(3 * plan.Cells);
        // The lists' starts, two distance arrays and the block sums, then where each instance's
        // shapes start among the placed items, which change only with the instances' groups.
        var firstsAt = 3 * plan.Cells + 1024;
        var scratch = _scratch.Handle;
        _scratch.Reserve(firstsAt + instanceCount + 1);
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
            DimsX = (uint)dims.X,
            DimsY = (uint)dims.Y,
            DimsZ = (uint)dims.Z,
            Cells = (uint)plan.Cells,
            Origin = new System.Numerics.Vector4(origin, grid.Cell),
            Sizes = new System.Numerics.Vector4(grid.Guard, 0f, 0f, 0f),
            Items = (uint)plan.Items,
            Kept = (uint)(plan.PoolStart - plan.KeptStart),
            KeptStart = (uint)plan.KeptStart,
            PoolStart = (uint)plan.PoolStart,
            Instances = (uint)instanceCount,
            SceneItems = (uint)plan.SceneItems,
            FirstsAt = (uint)firstsAt,
        };
        _renderer.UpdateBuffer(_params, 0, System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref _current, 1));
        Pending = true;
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
            ])
            .Record(this, Record);
    }

    private static uint Groups(uint count, uint size) => Math.Max(1u, (count + size - 1u) / size);

    private static void Record(SdfGridGpu self, ref PassRecording pass, int _)
    {
        var p = self._current;
        var cells = Groups(p.Cells, 256u);
        var items = Groups(p.Items, 256u);
        ReadOnlySpan<uint> groups =
        [
            Groups(p.Instances, 64u), cells, items, Groups(p.Cells, 1024u), 1u, cells, items, cells,
            cells, cells, cells, cells, cells,
        ];
        for (var i = 0; i < self._pipelines.Length; i++)
        {
            pass.Encoder.SetComputePipeline(self._pipelines[i]);
            pass.SetBindGroup(0);
            pass.Encoder.Dispatch(new DispatchCommand(groups[i], 1, 1));
        }
        self.Pending = false;
    }

    public void Dispose()
    {
        foreach (var pipeline in _pipelines) _renderer.DestroyComputePipeline(pipeline);
        _renderer.DestroyBuffer(_params);
        _items.Dispose();
        _atomics.Dispose();
        _scratch.Dispose();
    }
}
