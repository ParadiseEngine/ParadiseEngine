using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>The scene as the field shaders read it: the frame uniforms and the packed shapes,
/// uploaded once a frame for every pass that traces the field.</summary>
internal sealed class SdfSceneData : IDisposable
{
    /// <summary>Shapes the buffer holds before it first has to grow: the scenes of the package's
    /// README and samples fit, so they never reallocate.</summary>
    internal const int InitialShapeCapacity = 256;

    /// <summary>Lights the light buffer holds before it first has to grow.</summary>
    internal const int InitialLightCapacity = 8;

    /// <summary>Up to this many shapes a ray tests them in a list (the shader's <c>SDF_LIST_SHAPES</c>).</summary>
    internal const int ListShapes = 64;

    private readonly IRenderer _renderer;
    private readonly SdfField _field = new();
    private readonly GrowingBuffer<SdfShapeGpu> _shapes;
    private readonly GrowingBuffer<SdfLightGpu> _lightBuffer;
    private readonly GrowingBuffer<SdfBvhNodeGpu> _hierarchy;
    private readonly GrowingBuffer<uint> _gridBuffer;
    private readonly GrowingBuffer<SdfInstanceGpu> _instanceBuffer;
    private readonly GrowingBuffer<SdfShapeGpu> _groupShapeBuffer;
    private readonly SdfGrid _grid = new();
    private readonly SdfGridGpu _gpuGrid;
    private bool _gridDeclared;
    // Every instance's shapes, in instance and then group order: grown world spheres, list entries.
    private Vector4[] _instanceSpheres = [];
    private uint[] _instanceEntries = [];
    private int _instanceShapeCount;
    private int[] _instanceFirsts = [0];
    private SdfInstance[] _packedInstances = [];
    private int _packedInstanceCount = -1;
    private SdfShape[] _packedGroupShapes = [];
    private int[] _packedGroupSizes = [];
    private int _packedGroupCount = -1;
    private SdfLightGpu[] _lights = new SdfLightGpu[InitialLightCapacity];
    private SdfShape[] _packed = [];
    private int _packedCount = -1;
    private bool _uploaded;

    public SdfSceneData(IRenderer renderer)
    {
        _renderer = renderer;
        FrameBuffer = renderer.CreateBuffer(new BufferDesc(
            "SdfFrameUniforms", FrameBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
        _shapes = new GrowingBuffer<SdfShapeGpu>(renderer, "SdfShapes", InitialShapeCapacity);
        _lightBuffer = new GrowingBuffer<SdfLightGpu>(renderer, "SdfLights", InitialLightCapacity);
        _hierarchy = new GrowingBuffer<SdfBvhNodeGpu>(renderer, "SdfHierarchy", SdfHierarchy.Capacity(InitialShapeCapacity));
        // CopySrc so that tests can read back the lists a frame drew from.
        _gridBuffer = new GrowingBuffer<uint>(renderer, "SdfGrid", 64, BufferUsage.CopySrc);
        _instanceBuffer = new GrowingBuffer<SdfInstanceGpu>(renderer, "SdfInstances", 1);
        _groupShapeBuffer = new GrowingBuffer<SdfShapeGpu>(renderer, "SdfGroupShapes", 1);
        _gpuGrid = new SdfGridGpu(renderer);
    }

    /// <summary>Whether a scene's grid is built, and its lists pruned, on the GPU
    /// (<see cref="SdfGridGpu"/>). Off, the CPU builds it
    /// (<see cref="SdfGrid.Build(SdfShapeGpu[], int, ReadOnlySpan{Vector4}, ReadOnlySpan{uint})"/>) and
    /// prunes a still scene's lists on a worker: the reference the tests hold the GPU's grid to.</summary>
    internal bool GpuGrid { get; set; } = true;

    /// <summary>Adds the pass that builds the grid on the GPU to the frame, once, if the scene
    /// changed since the last build.</summary>
    public void DeclareGridBuild(FrameGraph graph)
    {
        if (_gridDeclared) return;
        _gridDeclared = true;
        _gpuGrid.Declare(graph, _gridBuffer.Handle, _gridBuffer.Bytes, this);
    }

    // The placed instances (binding 11) and every group's packed shapes, one after the other
    // (binding 12), which only the instanced programs read.
    public BufferHandle InstanceBuffer => _instanceBuffer.Handle;
    public ulong InstanceBytes => _instanceBuffer.Bytes;
    public BufferHandle GroupShapeBuffer => _groupShapeBuffer.Handle;
    public ulong GroupShapeBytes => _groupShapeBuffer.Bytes;
    public int InstanceCount { get; private set; }

    /// <summary>Whether the frame folds through the grid: a scene of many shapes, or one with instances.</summary>
    public bool UsesGrid => ShapeCount > SdfGrid.MinShapes || InstanceCount > 0;

    /// <summary>Which of each field program's variants the scene runs: 0 for the list or hierarchy,
    /// 1 for the grid, 2 for the grid with instances.</summary>
    public int ProgramVariant => InstanceCount > 0 ? 2 : UsesGrid ? 1 : 0;

    /// <summary>The name suffix of variant <paramref name="variant"/>'s programs.</summary>
    public static string ProgramSuffix(int variant) => variant switch { 1 => "Grid", 2 => "Instanced", _ => "" };

    public static ulong FrameBytes => (ulong)Unsafe.SizeOf<SdfFrameUniformsGpu>();

    public BufferHandle FrameBuffer { get; }

    // The storage buffers below are replaced by larger ones when a scene outgrows them, so a pass
    // reads them and their sizes after Upload, each frame, and binds them whole.

    /// <summary>The packed shapes (binding 1).</summary>
    public BufferHandle ShapeBuffer => _shapes.Handle;
    public ulong ShapeBytes => _shapes.Bytes;
    public int ShapeCapacity => _shapes.Capacity;

    /// <summary>The packed lights (binding 7).</summary>
    public BufferHandle LightBuffer => _lightBuffer.Handle;
    public ulong LightBytes => _lightBuffer.Bytes;
    public int LightCapacity => _lightBuffer.Capacity;

    /// <summary>The shapes' bounding hierarchy (binding 8).</summary>
    public BufferHandle HierarchyBuffer => _hierarchy.Handle;
    public ulong HierarchyBytes => _hierarchy.Bytes;

    /// <summary>The grid of shape lists (binding 9), which samples of a scene of more than
    /// <see cref="SdfGrid.MinShapes"/> shapes fold instead of their ray's selection.</summary>
    public BufferHandle GridBuffer => _gridBuffer.Handle;
    public ulong GridBytes => _gridBuffer.Bytes;

    /// <summary>The grid the last upload built; empty for a scene the grid does not serve.</summary>
    internal SdfGrid Grid => _grid;

    public int ShapeCount { get; private set; }
    public int LightCount { get; private set; }

    public void BeginFrame()
    {
        _uploaded = false;
        _gridDeclared = false;
    }

    /// <summary>Packs and uploads the frame's scene the first time a feature asks for it.</summary>
    public void Upload(SdfContext ctx)
    {
        if (_uploaded) return;
        var scene = ctx.Scene;
        if (scene.Shapes.Count > SdfRenderer.MaxShapes)
            throw new ArgumentException($"The SDF scene supports at most {SdfRenderer.MaxShapes} shapes.");
        if (scene.Lights.Count > SdfRenderer.MaxLights)
            throw new ArgumentException($"The SDF scene supports at most {SdfRenderer.MaxLights} lights.");
        if (scene.Instances.Count > SdfRenderer.MaxInstances)
            throw new ArgumentException($"The SDF scene supports at most {SdfRenderer.MaxInstances} instances.");

        var shapes = CollectionsMarshal.AsSpan(scene.Shapes);
        LightCount = scene.Lights.Count;
        if (!Unchanged(shapes) || !InstancesUnchanged(scene))
        {
            StopPruning();
            PrunedListsUploaded = false;
            _pruneFailed = false;
            PackShapes(shapes, scene);
        }
        else if (UsesGrid && !_pruneFailed && (!_grid.Pruned || _pruning is not null))
        {
            // Until the worker's lists are uploaded: the grid reads pruned as soon as it finishes.
            ContinuePruning();
        }
        if (_lights.Length < LightCount) _lights = new SdfLightGpu[Math.Max(LightCount, _lights.Length * 2)];
        for (var i = 0; i < LightCount; i++) _lights[i] = Pack(scene.Lights[i]);
        _lightBuffer.Upload(_lights.AsSpan(0, LightCount));
        UploadFrame(ctx);
        _uploaded = true;
    }

    private Task? _pruning;
    private CancellationTokenSource? _stopPruning;

    /// <summary>Shortens a still scene's grid lists (<see cref="SdfGrid.Prune"/>) on a worker, and
    /// uploads them the first frame after it finishes: until then frames fold the whole lists, which
    /// draw the same image. A scene that moves every frame rebuilds its grid instead and never prunes.</summary>
    private void ContinuePruning()
    {
        if (_pruning is null)
        {
            _stopPruning = new CancellationTokenSource();
            var (grid, field, stop) = (_grid, _field, _stopPruning.Token);
            _pruning = Task.Run(() => grid.Prune(field.Packed, field.PackedInstances, field.PackedGroupShapes, stop));
            return;
        }
        if (!_pruning.IsCompleted) return;
        try
        {
            _pruning.GetAwaiter().GetResult();
        }
        catch
        {
            // Reported once; the scene keeps its whole lists, and prunes again only once it changes.
            _pruneFailed = true;
            throw;
        }
        finally
        {
            _pruning = null;
            _stopPruning!.Dispose();
            _stopPruning = null;
        }
        // The worker wrote Pruned; GetResult on its completed task orders that write before this read.
        if (!_grid.Pruned) return;
        _gridBuffer.Upload(_grid.Data);
        PrunedListsUploaded = true;
    }

    private bool _pruneFailed;

    /// <summary>Whether the frames now read the grid's pruned lists, for tests.</summary>
    internal bool PrunedListsUploaded { get; private set; }

    /// <summary>Stops a pruning in flight, before what it reads is packed again.</summary>
    private void StopPruning()
    {
        if (_pruning is null) return;
        _stopPruning!.Cancel();
        try
        {
            _pruning.GetAwaiter().GetResult();
        }
        finally
        {
            _pruning = null;
            _stopPruning.Dispose();
            _stopPruning = null;
        }
    }

    /// <summary>Whether the scene holds the shapes it held when they were last packed, byte for
    /// byte: then the packed shapes, their hierarchy or grid and their buffers stand as they are,
    /// and a still scene pays for none of it.</summary>
    private bool Unchanged(ReadOnlySpan<SdfShape> shapes) =>
        _packedCount == shapes.Length
        && MemoryMarshal.AsBytes(shapes).SequenceEqual(MemoryMarshal.AsBytes(_packed.AsSpan(0, _packedCount)));

    /// <summary>Whether the scene's groups and instances are byte for byte those last packed.</summary>
    private bool InstancesUnchanged(SdfScene scene)
    {
        var instances = CollectionsMarshal.AsSpan(scene.Instances);
        if (_packedInstanceCount != instances.Length
            || !MemoryMarshal.AsBytes(instances).SequenceEqual(MemoryMarshal.AsBytes(_packedInstances.AsSpan(0, _packedInstanceCount)))
            || _packedGroupCount != scene.Groups.Count)
            return false;
        var at = 0;
        for (var g = 0; g < scene.Groups.Count; g++)
        {
            var shapes = CollectionsMarshal.AsSpan(scene.Groups[g].Shapes);
            if (_packedGroupSizes[g] != shapes.Length
                || !MemoryMarshal.AsBytes(shapes).SequenceEqual(MemoryMarshal.AsBytes(_packedGroupShapes.AsSpan(at, shapes.Length))))
                return false;
            at += shapes.Length;
        }
        return true;
    }

    /// <summary>Keeps what <see cref="InstancesUnchanged"/> compares the next scene with.</summary>
    private void RememberInstances(SdfScene scene)
    {
        var groups = scene.Groups;
        var groupShapes = 0;
        foreach (var group in groups) groupShapes += group.Shapes.Count;
        if (_packedGroupShapes.Length < groupShapes) _packedGroupShapes = new SdfShape[Math.Max(groupShapes, _packedGroupShapes.Length * 2)];
        if (_packedGroupSizes.Length < groups.Count) _packedGroupSizes = new int[Math.Max(groups.Count, _packedGroupSizes.Length * 2)];
        var at = 0;
        for (var g = 0; g < groups.Count; g++)
        {
            CollectionsMarshal.AsSpan(groups[g].Shapes).CopyTo(_packedGroupShapes.AsSpan(at));
            _packedGroupSizes[g] = groups[g].Shapes.Count;
            at += groups[g].Shapes.Count;
        }
        _packedGroupCount = groups.Count;
        var instances = CollectionsMarshal.AsSpan(scene.Instances);
        if (_packedInstances.Length < instances.Length) _packedInstances = new SdfInstance[Math.Max(instances.Length, _packedInstances.Length * 2)];
        instances.CopyTo(_packedInstances);
        _packedInstanceCount = instances.Length;
    }

    /// <summary>Every instance's shapes as the grid bins them, in instance and then group order:
    /// each shape's bounds grown by its blend margin, placed. A group with an intersection, which
    /// reaches everywhere, gives each of its shapes the instance's whole sphere.</summary>
    private void PlaceInstanceShapes()
    {
        var count = _field.InstanceCount;
        var placed = _field.PlacedInstances;
        var packed = _field.PackedInstances;
        if (_instanceFirsts.Length < count + 1) _instanceFirsts = new int[Math.Max(count + 1, _instanceFirsts.Length * 2)];
        var firsts = _instanceFirsts;
        for (var k = 0; k < count; k++) firsts[k + 1] = firsts[k] + (int)packed[k].Group.Y;
        var total = firsts[count];
        if (_instanceSpheres.Length < total)
        {
            _instanceSpheres = new Vector4[Math.Max(total, _instanceSpheres.Length * 2)];
            _instanceEntries = new uint[_instanceSpheres.Length];
        }
        var spheres = _instanceSpheres;
        var entries = _instanceEntries;
        var shapes = _field.PackedGroupShapes;
        var field = _field;
        void Place(int k)
        {
            var transform = placed[k].Transform;
            var whole = field.GroupHasIntersection(placed[k].Group);
            var (first, shapeCount, scale) = ((int)packed[k].Group.X, (int)packed[k].Group.Y, packed[k].Group.Z);
            var at = firsts[k];
            for (var s = 0; s < shapeCount; s++)
            {
                ref readonly var shape = ref shapes[first + s];
                spheres[at + s] = whole
                    ? packed[k].Bounds
                    : new Vector4(Vector3.Transform(new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z), transform),
                        (shape.Bounds.W + shape.Cull.X) * scale * 1.001f + 1e-4f);
                entries[at + s] = SdfGrid.InstanceEntry(k, s);
            }
        }
        if (count > ParallelPlacing) Parallel.For(0, count, Place);
        else for (var k = 0; k < count; k++) Place(k);
        _instanceShapeCount = total;
    }

    /// <summary>Instances from which placing their shapes is split across threads.</summary>
    private const int ParallelPlacing = 1024;

    private void PackShapes(ReadOnlySpan<SdfShape> shapes, SdfScene scene)
    {
        // Forgotten first, so that a scene Set rejects is packed again next frame, not taken as done.
        _packedCount = -1;
        _packedInstanceCount = -1;
        _field.Set(shapes, scene.Groups, CollectionsMarshal.AsSpan(scene.Instances));
        ShapeCount = _field.Count;
        InstanceCount = _field.InstanceCount;
        _shapes.Upload(_field.Shapes);
        _groupShapeBuffer.Upload(_field.GroupShapes);
        _instanceBuffer.Upload(_field.Instances);
        // The GPU places the instances' shapes for its own build; the CPU's places them here.
        if (!(UsesGrid && GpuGrid)) PlaceInstanceShapes();
        // The shader reads the list, the hierarchy or the grid by the shape count; the others keep
        // whatever they last held.
        if (UsesGrid && GpuGrid)
        {
            var plan = _grid.PlanGpu(_field.Packed, _field.Count, _field.PlacedInstances, _field.PackedInstances, _field.InstanceCount, _field.PackedGroupShapes);
            _gridBuffer.Reserve(plan.Capacity);
            // The header and the kept list; the GPU writes the records and lists between and after.
            var data = _grid.Data;
            _renderer.UpdateBuffer(_gridBuffer.Handle, 0, data[..SdfGrid.HeaderUints]);
            if (data.Length > plan.KeptStart) _renderer.UpdateBuffer(_gridBuffer.Handle, (ulong)plan.KeptStart * sizeof(uint), data[plan.KeptStart..]);
            _gpuGrid.Prepare(_grid, plan, _field.PackedInstances, _field.InstanceCount);
        }
        else if (UsesGrid)
        {
            _grid.Build(_field.Packed, _field.Count, _instanceSpheres.AsSpan(0, _instanceShapeCount), _instanceEntries.AsSpan(0, _instanceShapeCount));
        }
        else
        {
            _grid.Clear();
            if (ShapeCount > ListShapes)
            {
                _field.BuildHierarchy();
                _hierarchy.Upload(_field.Hierarchy);
            }
        }
        if (!(UsesGrid && GpuGrid)) _gridBuffer.Upload(_grid.Data);
        if (_packed.Length < shapes.Length) _packed = new SdfShape[Math.Max(shapes.Length, _packed.Length * 2)];
        shapes.CopyTo(_packed);
        _packedCount = shapes.Length;
        RememberInstances(scene);
    }

    private void UploadFrame(SdfContext ctx)
    {
        var scene = ctx.Scene;
        var tracing = scene.Tracing;
        var sky = scene.Sky;
        var fog = scene.Fog;
        var reflections = scene.Reflections;
        var uniforms = new SdfFrameUniformsGpu
        {
            InvViewProj = ctx.InverseViewProjection,
            ViewProj = ctx.ViewProjection,
            Counts = new Vector4(ShapeCount, LightCount, Math.Clamp(tracing.MaxSteps, 1, 512),
                MathF.Max(FinitePositive(tracing.MaxDistance), 0.001f)),
            Trace = new Vector4(
                float.IsFinite(tracing.SurfaceEpsilon) ? Math.Clamp(tracing.SurfaceEpsilon, 1e-5f, 0.1f) : 0.001f,
                tracing.Shadows ? MathF.Max(FinitePositive(tracing.ShadowSharpness), 0.01f) : 0f,
                MathF.Min(FinitePositive(tracing.AmbientOcclusion), 1f),
                FinitePositive(sky.AmbientIntensity)),
            SkyZenith = new Vector4(FinitePositive(sky.Zenith), 0f),
            SkyHorizon = new Vector4(FinitePositive(sky.Horizon), 0f),
            SkyGround = new Vector4(FinitePositive(sky.Ground), 0f),
            FogColor = new Vector4(FinitePositive(fog.Color), fog.Enabled ? FinitePositive(fog.Density) : 0f),
            FogShape = new Vector4(FinitePositive(fog.HeightFalloff), float.IsFinite(fog.BaseHeight) ? fog.BaseHeight : 0f,
                FinitePositive(fog.StartDistance), float.IsFinite(fog.MaxOpacity) ? Math.Clamp(fog.MaxOpacity, 0f, 1f) : 1f),
            Reflections = new Vector4(
                reflections.Enabled && float.IsFinite(reflections.MaxRoughness) ? Math.Clamp(reflections.MaxRoughness, 0f, 1f) : -1f,
                Math.Clamp(reflections.MaxSteps, 1, 256),
                MathF.Max(FinitePositive(reflections.MaxDistance), 0.001f),
                reflections.Shadows ? 1f : 0f),
            CameraPosition = new Vector4(Finite(ctx.CameraPosition), 1f),
            Occlusion = OcclusionReach(tracing),
        };
        _renderer.UpdateBuffer<SdfFrameUniformsGpu>(FrameBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
    }

    /// <summary>A storage buffer that doubles until it holds what it is given. A replaced buffer is
    /// released once the work already submitted with it completes, and the bind groups over it age
    /// out of the cache, since a group over the new buffer has a different key.</summary>
    internal sealed class GrowingBuffer<T> : IDisposable where T : unmanaged
    {
        private readonly IRenderer _renderer;
        private readonly string _name;

        private readonly BufferUsage _extraUsage;

        public GrowingBuffer(IRenderer renderer, string name, int capacity, BufferUsage extraUsage = default)
        {
            _renderer = renderer;
            _name = name;
            _extraUsage = extraUsage;
            Capacity = capacity;
            Handle = Create(capacity);
        }

        public BufferHandle Handle { get; private set; }
        public int Capacity { get; private set; }
        public ulong Bytes => (ulong)(Unsafe.SizeOf<T>() * Capacity);

        /// <summary>Grows to hold <paramref name="count"/> items, for a buffer the GPU fills; what it
        /// held is lost when it grows.</summary>
        public void Reserve(int count)
        {
            if (count <= Capacity) return;
            var capacity = Capacity;
            while (capacity < count) capacity *= 2;
            var replacement = Create(capacity);
            _renderer.DestroyBuffer(Handle);
            Handle = replacement;
            Capacity = capacity;
        }

        public void Upload(ReadOnlySpan<T> items)
        {
            if (items.Length > Capacity)
            {
                var capacity = Capacity;
                while (capacity < items.Length) capacity *= 2;
                var replacement = Create(capacity);
                _renderer.DestroyBuffer(Handle);
                Handle = replacement;
                Capacity = capacity;
            }
            if (items.Length > 0) _renderer.UpdateBuffer(Handle, 0, items);
        }

        private BufferHandle Create(int capacity) => _renderer.CreateBuffer(new BufferDesc(
            _name, (ulong)(Unsafe.SizeOf<T>() * capacity), BufferUsage.Storage | BufferUsage.CopyDst | _extraUsage));

        public void Dispose() => _renderer.DestroyBuffer(Handle);
    }

    internal static SdfLightGpu Pack(SdfLight light)
    {
        var direction = light.Direction;
        var length = direction.Length();
        // A degenerate direction lights from above rather than poisoning the frame with NaN.
        direction = float.IsFinite(length) && length > 1e-6f ? direction / length : Vector3.UnitY;
        // The cone narrows from the outer angle to the inner, which must stay the smaller.
        var outer = float.IsFinite(light.OuterConeAngle) ? Math.Clamp(light.OuterConeAngle, 0.002f, MathF.PI / 2f - 0.001f) : MathF.PI / 6f;
        var inner = float.IsFinite(light.InnerConeAngle) ? Math.Clamp(light.InnerConeAngle, 0f, outer - 0.001f) : 0f;
        return new SdfLightGpu
        {
            PositionType = new Vector4(Finite(light.Position), (float)light.Type),
            DirectionRange = new Vector4(direction, FinitePositive(light.Range)),
            ColorShadow = new Vector4(
                FinitePositive(light.Color) * FinitePositive(light.Intensity), light.CastsShadows ? 1f : 0f),
            Spot = new Vector4(MathF.Cos(outer), MathF.Cos(inner), 0f, 0f),
        };
    }

    /// <summary>Ambient occlusion's reach, or 0 where occlusion has no strength.</summary>
    /// <remarks>The eye ray's selection widens by the reach, so a long one would make every sample
    /// dearer for nothing in a frame without occlusion. Occlusion never runs at zero strength, so
    /// the shader never divides by the zero. A second component for the selection alone would be
    /// clearer, but reading it cost the base scene program 20% on Dozen.</remarks>
    private static Vector4 OcclusionReach(SdfTracing tracing)
    {
        var reach = float.IsFinite(tracing.AmbientOcclusionReach) ? Math.Clamp(tracing.AmbientOcclusionReach, 1e-4f, 1e4f) : 0.13f;
        return new Vector4(tracing.AmbientOcclusion > 0f ? reach : 0f, 0f, 0f, 0f);
    }

    private static float FinitePositive(float value) => float.IsFinite(value) ? MathF.Max(value, 0f) : 0f;

    private static Vector3 FinitePositive(Vector3 value) =>
        new(FinitePositive(value.X), FinitePositive(value.Y), FinitePositive(value.Z));

    private static Vector3 Finite(Vector3 value) => new(
        float.IsFinite(value.X) ? value.X : 0f, float.IsFinite(value.Y) ? value.Y : 0f, float.IsFinite(value.Z) ? value.Z : 0f);

    public void Dispose()
    {
        StopPruning();
        _gpuGrid.Dispose();
        _renderer.DestroyBuffer(FrameBuffer);
        _shapes.Dispose();
        _lightBuffer.Dispose();
        _hierarchy.Dispose();
        _gridBuffer.Dispose();
        _instanceBuffer.Dispose();
        _groupShapeBuffer.Dispose();
    }
}
