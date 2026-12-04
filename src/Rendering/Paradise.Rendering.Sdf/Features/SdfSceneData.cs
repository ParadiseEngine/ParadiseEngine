using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
    private readonly SdfGrid _grid = new();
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
        _gridBuffer = new GrowingBuffer<uint>(renderer, "SdfGrid", 64);
    }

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

    public void BeginFrame() => _uploaded = false;

    /// <summary>Packs and uploads the frame's scene the first time a feature asks for it.</summary>
    public void Upload(SdfContext ctx)
    {
        if (_uploaded) return;
        var scene = ctx.Scene;
        if (scene.Shapes.Count > SdfRenderer.MaxShapes)
            throw new ArgumentException($"The SDF scene supports at most {SdfRenderer.MaxShapes} shapes.");
        if (scene.Lights.Count > SdfRenderer.MaxLights)
            throw new ArgumentException($"The SDF scene supports at most {SdfRenderer.MaxLights} lights.");

        var shapes = CollectionsMarshal.AsSpan(scene.Shapes);
        LightCount = scene.Lights.Count;
        if (!Unchanged(shapes)) PackShapes(shapes);
        if (_lights.Length < LightCount) _lights = new SdfLightGpu[Math.Max(LightCount, _lights.Length * 2)];
        for (var i = 0; i < LightCount; i++) _lights[i] = Pack(scene.Lights[i]);
        _lightBuffer.Upload(_lights.AsSpan(0, LightCount));
        UploadFrame(ctx);
        _uploaded = true;
    }

    /// <summary>Whether the scene holds the shapes it held when they were last packed, byte for
    /// byte: then the packed shapes, their hierarchy or grid and their buffers stand as they are,
    /// and a still scene pays for none of it.</summary>
    private bool Unchanged(ReadOnlySpan<SdfShape> shapes) =>
        _packedCount == shapes.Length
        && MemoryMarshal.AsBytes(shapes).SequenceEqual(MemoryMarshal.AsBytes(_packed.AsSpan(0, _packedCount)));

    private void PackShapes(ReadOnlySpan<SdfShape> shapes)
    {
        // Forgotten first, so that a scene Set rejects is packed again next frame, not taken as done.
        _packedCount = -1;
        _field.Set(shapes);
        ShapeCount = _field.Count;
        _shapes.Upload(_field.Shapes);
        // The shader reads the list, the hierarchy or the grid by the shape count; the others keep
        // whatever they last held.
        if (ShapeCount > SdfGrid.MinShapes)
        {
            _grid.Build(_field.Packed, _field.Count);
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
        _gridBuffer.Upload(_grid.Data);
        if (_packed.Length < shapes.Length) _packed = new SdfShape[Math.Max(shapes.Length, _packed.Length * 2)];
        shapes.CopyTo(_packed);
        _packedCount = shapes.Length;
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
    private sealed class GrowingBuffer<T> : IDisposable where T : unmanaged
    {
        private readonly IRenderer _renderer;
        private readonly string _name;

        public GrowingBuffer(IRenderer renderer, string name, int capacity)
        {
            _renderer = renderer;
            _name = name;
            Capacity = capacity;
            Handle = Create(capacity);
        }

        public BufferHandle Handle { get; private set; }
        public int Capacity { get; private set; }
        public ulong Bytes => (ulong)(Unsafe.SizeOf<T>() * Capacity);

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
            _name, (ulong)(Unsafe.SizeOf<T>() * capacity), BufferUsage.Storage | BufferUsage.CopyDst));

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
        _renderer.DestroyBuffer(FrameBuffer);
        _shapes.Dispose();
        _lightBuffer.Dispose();
        _hierarchy.Dispose();
        _gridBuffer.Dispose();
    }
}
