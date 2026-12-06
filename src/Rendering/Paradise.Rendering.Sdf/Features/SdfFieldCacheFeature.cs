using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>The field cache: a volume over a grid scene's grid (<see cref="SdfTargets.FieldCache"/>)
/// holding, per texel, the field of its cell's list at its centre and the direction it grows in, from
/// which reflection and probe rays, and the shadows that light what they reach, read the field away
/// from surfaces instead of folding the cell's list. Opt-in: <see cref="SdfFeatures.FieldCache"/> is
/// off by default.</summary>
/// <remarks>
/// <para>A sample extrapolates along the direction of the texel it lies in, and reads the cache only
/// where that says the list's surfaces lie at least half a texel away (a quarter for shadows): a
/// ray's hit, and every sample near a surface, still fold the list. Texels split each cell evenly,
/// two to a side, so a texel's list is that of every point in it and steps stay within the cell's
/// clearance as a fold's do.</para>
/// <para>What changes in the image: reflections and the probes' light, where the shadows lighting
/// what their rays reach fall a little differently, as the extrapolation lets them. The eye ray, its
/// shadows and its occlusion fold the field as without the cache, and what a reflection or probe ray
/// hits is the same surface, though its march can land elsewhere within the hit threshold.</para>
/// <para>It runs for grid scenes with reflections or probes, the frames whose programs trace
/// secondary rays; those run programs of their own (the <c>*Cached</c> entry files), so a frame
/// without it runs exactly the programs it always did.</para>
/// <para>The volume is built whole in a frame whose scene holds still or moves in part, and after
/// that again only in the bricks of 8x8x8 texels that the moved items' lists reach, before and
/// after the move. A frame that changes the scene throughout draws without it: built whole every
/// frame it would cost more than it saves. It takes 8 bytes a texel, eight texels a cell: up to
/// 64 MiB at <see cref="SdfGrid.MaxCells"/> cells.</para>
/// </remarks>
public sealed class SdfFieldCacheFeature : IRenderFeature
{
    /// <summary>Texels along each axis of a brick, the build's unit of work.</summary>
    public const int BrickSize = 8;

    /// <summary>Texels along each side of a grid cell.</summary>
    public const int TexelsPerCell = 2;

    /// <summary>The longest a 3D texture may be along an axis on every WebGPU device.</summary>
    private const int MaxDimension = 2048;

    /// <summary>Workgroups a dispatch has at most along x (the shader's <c>SDF_CACHE_MOST_GROUPS</c>).</summary>
    private const uint MostGroups = 65535;

    /// <summary>Published in the frames that keep the volume an earlier frame built, which bind it by
    /// view and read it as history.</summary>
    internal const string Held = "Sdf.FieldCache.Held";

    private readonly SdfContext _ctx;
    private readonly RenderPipeline _pipeline;
    // For the grid ([1]) and for the grid with instances ([2]), as SdfSceneData.ProgramVariant picks.
    private readonly ComputePipelineHandle[] _pipelines = new ComputePipelineHandle[3];
    private readonly BindGroupLayoutDesc[] _layouts = new BindGroupLayoutDesc[3];
    private readonly GraphBinding[] _bindings = new GraphBinding[16];
    private readonly SdfSceneData.GrowingBuffer<uint> _brickBuffer;
    private int _variant;

    // What the volume holds: the grid it was built over, the scene version, and every item's and
    // instance's sphere it was built with, which a partial update reads where they were.
    private Volume? _built;
    private int _builtVersion;
    private int _seenVersion = -1;
    private Vector4[] _itemSpheres = [];
    private Vector4[] _instanceSpheres = [];
    private int _itemCount;
    private int _instanceCount;
    private float[] _groupReach = [];

    // This frame's bricks to build: which are marked, and their indices.
    private bool[] _marked = [];
    private uint[] _bricks = [];
    private int _listed;
    private uint _dispatched;
    private bool _allocated;
    private bool _building;
    private bool _recorded;

    internal SdfFieldCacheFeature(SdfContext ctx, RenderPipeline pipeline)
    {
        _ctx = ctx;
        _pipeline = pipeline;
        for (var variant = 1; variant < 3; variant++)
        {
            var program = SdfContext.LoadProgram("Shaders.sdfFieldCache" + SdfSceneData.ProgramSuffix(variant));
            SdfUniformLayout.ValidateShapes(program);
            SdfUniformLayout.ValidateFieldCache(program);
            _layouts[variant] = SdfContext.FindGroup(program, 0);
            _pipelines[variant] = ctx.Renderer.CreateComputePipeline(program, "cacheMain");
        }
        _brickBuffer = new SdfSceneData.GrowingBuffer<uint>(ctx.Renderer, "SdfFieldCacheBricks", 64);
    }

    public FeatureDefinition Definition => SdfFeatures.FieldCache;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether the last frame this feature ran in offered the cache.</summary>
    public bool Ran { get; private set; }

    /// <summary>Bricks the last frame this feature ran in built: every brick, some, or none.</summary>
    public int BricksBuilt { get; private set; }

    /// <summary>Bricks in the volume the last frame this feature ran in offered.</summary>
    public int Bricks { get; private set; }

    /// <summary>The volume's texels along each axis, as the last frame this feature ran in laid it out.</summary>
    public (int X, int Y, int Z) Texels => _built?.Dims ?? default;

    /// <summary>The volume, for tests to read back.</summary>
    internal TextureHandle VolumeTexture => _ctx.Targets.Texture(SdfTargets.FieldCache);

    public void Resize(uint width, uint height)
    {
    }

    public void OnEnabledChanged(bool enabled)
    {
        Ran = false;
        if (!enabled) Release();
    }

    /// <summary>The volume over a grid: its low corner, texel side and texels along each axis.</summary>
    private readonly record struct Volume(Vector3 Origin, float Texel, (int X, int Y, int Z) Dims, float Cell, float Guard)
    {
        public (int X, int Y, int Z) Bricks => (Up(Dims.X), Up(Dims.Y), Up(Dims.Z));

        private static int Up(int texels) => (texels + BrickSize - 1) / BrickSize;
    }

    /// <summary>Whether the frame traces secondary rays through a grid: reflections, or probes.</summary>
    private bool Serves(SdfSceneData data)
    {
        if (!data.UsesGrid || data.Grid.Dims.X == 0) return false;
        var scene = _ctx.Scene;
        var reflections = scene.Reflections.Enabled && _pipeline.IsEnabled(SdfFeatures.Scene.Id);
        var probes = scene.Gi.Enabled && _pipeline.IsEnabled(SdfFeatures.Gi.Id);
        return reflections || probes;
    }

    private static Volume? Over(SdfGrid grid)
    {
        var dims = (grid.Dims.X * TexelsPerCell, grid.Dims.Y * TexelsPerCell, grid.Dims.Z * TexelsPerCell);
        if (dims.Item1 > MaxDimension || dims.Item2 > MaxDimension || dims.Item3 > MaxDimension) return null;
        return new Volume(grid.Origin, grid.Cell / TexelsPerCell, dims, grid.Cell, grid.Guard);
    }

    public void Setup(in FrameContext frame)
    {
        Ran = false;
        BricksBuilt = 0;
        var data = _ctx.SceneData;
        data.Upload(_ctx);
        if (!Serves(data) || Over(data.Grid) is not { } volume)
        {
            Release();
            return;
        }
        // The build folds the grid, so it comes after the grid's own build.
        data.DeclareGridBuild(frame.Graph);
        _variant = data.ProgramVariant;

        var recreated = _ctx.Targets.Ensure(SdfTargets.FieldCache, new TextureDesc(
            null, (uint)volume.Dims.X, (uint)volume.Dims.Y, (uint)volume.Dims.Z, 1, 1, TextureDimension.D3, SdfTargets.FieldCacheFormat,
            TextureUsage.StorageBinding | TextureUsage.TextureBinding));
        _allocated = true;
        var (bx, by, bz) = volume.Bricks;
        Bricks = bx * by * bz;
        _listed = 0;
        var build = recreated || _built != volume ? Build.Whole : Plan(data, volume);
        var changed = data.FieldVersion != _seenVersion;
        _seenVersion = data.FieldVersion;
        if (build == Build.Whole && changed && !MovesInPart(data))
        {
            // Built whole every frame, the volume would cost a scene that changes throughout more
            // than it saves: the frame draws without it, and the volume is built once the scene
            // holds still, or moves in part.
            _built = null;
            return;
        }
        if (build == Build.Whole) Snapshot(data);
        _built = volume;
        _builtVersion = data.FieldVersion;
        (_building, _recorded) = (build != Build.None, false);

        var uniforms = new SdfFieldCacheUniformsGpu
        {
            Origin = new Vector4(volume.Origin, 1f / volume.Texel),
            Dims = new Vector4(volume.Dims.X, volume.Dims.Y, volume.Dims.Z, volume.Texel),
            Bricks = new Vector4(bx, by, bz, build == Build.Listed ? _listed : 0),
        };
        _ctx.Renderer.UpdateBuffer<SdfFieldCacheUniformsGpu>(_ctx.FieldCacheUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var target = frame.Graph.Texture(SdfTargets.FieldCache);
        if (build == Build.None)
        {
            frame.Blackboard.Publish(Held, target);
        }
        else
        {
            if (build == Build.Listed) _brickBuffer.Upload(_bricks.AsSpan(0, _listed));
            _dispatched = build == Build.Listed ? (uint)_listed : (uint)Bricks;
            BricksBuilt = (int)_dispatched;
            var layout = _layouts[_variant];
            frame.Graph.AddComputePass("Sdf.FieldCache", RenderPassEvent.BeforeShadows, offset: 1)
                // The volume serves the frames after this one too, whether or not this one reads it.
                .NeverCull()
                .BindGroup(0, "SdfFieldCache", layout, SdfContext.Declared(layout,
                [
                    GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes),
                    GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes),
                    // Never read, but the program's layout declares it with the field it includes, and
                    // WebGPU binds every entry of a layout.
                    GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes),
                    GraphBinding.Buffer(9, data.GridBuffer, 0, data.GridBytes),
                    GraphBinding.Buffer(11, data.InstanceBuffer, 0, data.InstanceBytes),
                    GraphBinding.Buffer(12, data.GroupShapeBuffer, 0, data.GroupShapeBytes),
                    GraphBinding.StorageTexture(18, target),
                    GraphBinding.Buffer(20, _ctx.FieldCacheUniforms, 0, SdfContext.FieldCacheBytes),
                    GraphBinding.Buffer(21, _brickBuffer.Handle, 0, _brickBuffer.Bytes),
                ], _bindings))
                // A partial build keeps the texels it does not write.
                .ReadsHistory(target)
                .Record(this, Record);
        }
        frame.Blackboard.Publish(SdfResults.FieldCache, target);
        Ran = true;
    }

    private enum Build
    {
        None,
        Listed,
        Whole,
    }

    /// <summary>Whether the frame's change to the scene moved only some items, as the grid followed
    /// them: the frames after it can then update the volume in part.</summary>
    private static bool MovesInPart(SdfSceneData data) => data.GpuGrid && data.Grid.Followed && !data.Grid.MovedKept;

    /// <summary>What this frame builds of a volume laid out as the last: nothing if the scene is the
    /// one it was built from, the bricks the moved items reach if only they moved, the whole volume
    /// otherwise.</summary>
    private Build Plan(SdfSceneData data, Volume volume)
    {
        if (data.FieldVersion == _builtVersion) return Build.None;
        var (grid, field) = (data.Grid, data.Field);
        // A frame this feature did not see, a grid built rather than updated, or a shape every list
        // keeps that moved: what changed is not known item by item.
        if (data.FieldVersion != _builtVersion + 1 || !data.GpuGrid || !grid.Followed || grid.MovedKept
            || grid.SceneItems != _itemCount || field.InstanceCount != _instanceCount) return Build.Whole;

        var (bx, by, bz) = volume.Bricks;
        var total = bx * by * bz;
        if (_marked.Length < total) _marked = new bool[total];
        if (_bricks.Length < total) _bricks = new uint[total];
        foreach (var i in grid.MovedItems)
        {
            Mark(volume, _itemSpheres[i]);
            _itemSpheres[i] = grid.Item(i).Sphere;
            Mark(volume, _itemSpheres[i]);
        }
        foreach (var k in field.ChangedInstances)
        {
            Mark(volume, _instanceSpheres[k]);
            _instanceSpheres[k] = InstanceSphere(field, k);
            Mark(volume, _instanceSpheres[k]);
        }
        for (var n = 0; n < _listed; n++) _marked[_bricks[n]] = false;
        return _listed == 0 ? Build.None : _listed * 2 > total ? Build.Whole : Build.Listed;
    }

    /// <summary>Marks the bricks whose texels' lists a sphere can be in: those of every cell within
    /// the grid's guard of it.</summary>
    private void Mark(Volume volume, Vector4 sphere)
    {
        // The cells whose box comes within the guard of the sphere, a hair wider for rounding, and
        // the bricks their texels lie in.
        var reach = (sphere.W + volume.Guard) * 1.001f + 1e-4f;
        var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
        var (bx, by, bz) = volume.Bricks;
        var cells = new Vector3(volume.Dims.X, volume.Dims.Y, volume.Dims.Z) / TexelsPerCell;
        var lowCell = Floor((center - new Vector3(reach) - volume.Origin) / volume.Cell);
        var highCell = Floor((center + new Vector3(reach) - volume.Origin) / volume.Cell);
        if (!float.IsFinite(lowCell.X + lowCell.Y + lowCell.Z + highCell.X + highCell.Y + highCell.Z)) return;
        lowCell = Vector3.Max(lowCell, Vector3.Zero);
        highCell = Vector3.Min(highCell, cells - Vector3.One);
        if (!(lowCell.X <= highCell.X && lowCell.Y <= highCell.Y && lowCell.Z <= highCell.Z)) return;
        var low = lowCell * TexelsPerCell / BrickSize;
        var high = (highCell * TexelsPerCell + new Vector3(TexelsPerCell - 1)) / BrickSize;
        for (var z = (int)low.Z; z <= Math.Min((int)high.Z, bz - 1); z++)
        for (var y = (int)low.Y; y <= Math.Min((int)high.Y, by - 1); y++)
        for (var x = (int)low.X; x <= Math.Min((int)high.X, bx - 1); x++)
        {
            var brick = x + bx * (y + by * z);
            if (_marked[brick]) continue;
            _marked[brick] = true;
            _bricks[_listed++] = (uint)brick;
        }
    }

    private static Vector3 Floor(Vector3 v) => new(MathF.Floor(v.X), MathF.Floor(v.Y), MathF.Floor(v.Z));

    /// <summary>Notes every item's and instance's sphere, for a later frame's partial update.</summary>
    private void Snapshot(SdfSceneData data)
    {
        var (grid, field) = (data.Grid, data.Field);
        _itemCount = grid.SceneItems;
        if (_itemSpheres.Length < _itemCount) _itemSpheres = new Vector4[Math.Max(_itemCount, _itemSpheres.Length * 2)];
        for (var i = 0; i < _itemCount; i++) _itemSpheres[i] = grid.Item(i).Sphere;
        _instanceCount = field.InstanceCount;
        if (_instanceSpheres.Length < _instanceCount) _instanceSpheres = new Vector4[Math.Max(_instanceCount, _instanceSpheres.Length * 2)];
        if (_groupReach.Length < field.GroupCount) _groupReach = new float[field.GroupCount];
        _groupReach.AsSpan().Fill(-1f);
        for (var k = 0; k < _instanceCount; k++) _instanceSpheres[k] = InstanceSphere(field, k);
    }

    /// <summary>A sphere about an instance's bounds that holds every one of its shapes' spheres as the
    /// grid bins them.</summary>
    private Vector4 InstanceSphere(SdfField field, int k)
    {
        ref readonly var instance = ref field.PackedInstances[k];
        var group = field.PlacedInstances[k].Group;
        if (_groupReach[group] < 0f)
        {
            // In the group's space, from the center the instance's bounds are placed about.
            var center = field.GroupReach(group);
            var (first, count) = ((int)instance.Group.X, (int)instance.Group.Y);
            var reach = 0f;
            for (var s = 0; s < count; s++)
            {
                ref readonly var shape = ref field.PackedGroupShapes[first + s];
                var offset = Vector3.Distance(new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z), new Vector3(center.X, center.Y, center.Z));
                reach = MathF.Max(reach, offset + shape.Bounds.W + shape.Cull.X);
            }
            _groupReach[group] = reach;
        }
        var radius = MathF.Max(instance.Bounds.W, _groupReach[group] * instance.Group.Z * 1.001f + 1e-4f);
        return instance.Bounds with { W = radius * 1.001f + 1e-4f };
    }

    private void Release()
    {
        _built = null;
        if (!_allocated) return;
        _allocated = false;
        _ctx.Targets.Release(SdfTargets.FieldCache);
    }

    /// <summary>A build the GPU never ran leaves the volume as it was: the next frame builds it whole.</summary>
    public void EndFrame(bool submitted)
    {
        if (_building && !(submitted && _recorded)) _built = null;
        _building = false;
    }

    private static void Record(SdfFieldCacheFeature self, ref PassRecording pass, int _)
    {
        self._recorded = true;
        pass.Encoder.SetComputePipeline(self._pipelines[self._variant]);
        pass.SetBindGroup(0);
        var groups = self._dispatched;
        pass.Encoder.Dispatch(new DispatchCommand(Math.Min(groups, MostGroups), (groups + MostGroups - 1) / MostGroups, 1));
    }

    /// <summary>Binds the field cache at 18 in a pass that reads it: through the graph in a frame that
    /// builds it, by view, as history, in one that keeps it.</summary>
    internal static bool TryOffer(SdfContext ctx, FrameBlackboard blackboard, out GraphBinding volume, out GraphTexture held, out bool history)
    {
        history = blackboard.TryGet(Held, out held);
        if (history)
        {
            volume = GraphBinding.View(18, ctx.Targets.View(SdfTargets.FieldCache));
            return true;
        }
        if (blackboard.TryGet(SdfResults.FieldCache, out var built))
        {
            volume = GraphBinding.Texture(18, built);
            return true;
        }
        volume = default;
        return false;
    }

    public void Dispose()
    {
        for (var variant = 1; variant < 3; variant++) _ctx.Renderer.DestroyComputePipeline(_pipelines[variant]);
        _brickBuffer.Dispose();
    }
}
