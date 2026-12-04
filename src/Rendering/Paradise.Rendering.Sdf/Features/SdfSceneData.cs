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

    private readonly IRenderer _renderer;
    private readonly SdfField _field = new();
    private SdfLightGpu[] _lights = new SdfLightGpu[InitialLightCapacity];
    private bool _uploaded;

    public SdfSceneData(IRenderer renderer)
    {
        _renderer = renderer;
        FrameBuffer = renderer.CreateBuffer(new BufferDesc(
            "SdfFrameUniforms", FrameBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
        ShapeCapacity = InitialShapeCapacity;
        ShapeBuffer = CreateShapeBuffer(ShapeCapacity);
        LightCapacity = InitialLightCapacity;
        LightBuffer = CreateLightBuffer(LightCapacity);
    }

    public static ulong FrameBytes => (ulong)Unsafe.SizeOf<SdfFrameUniformsGpu>();

    /// <summary>The size of <see cref="ShapeBuffer"/>, which passes bind whole.</summary>
    public ulong ShapeBytes => (ulong)(Unsafe.SizeOf<SdfShapeGpu>() * ShapeCapacity);

    public BufferHandle FrameBuffer { get; }

    /// <summary>The packed shapes. Replaced by a larger buffer when a scene outgrows it, so a pass
    /// reads it after <see cref="Upload"/>, each frame.</summary>
    public BufferHandle ShapeBuffer { get; private set; }

    /// <summary>Shapes <see cref="ShapeBuffer"/> holds; it only grows.</summary>
    public int ShapeCapacity { get; private set; }

    /// <summary>The packed lights, replaced like <see cref="ShapeBuffer"/> when a scene outgrows it.</summary>
    public BufferHandle LightBuffer { get; private set; }

    /// <summary>Lights <see cref="LightBuffer"/> holds; it only grows.</summary>
    public int LightCapacity { get; private set; }

    /// <summary>The size of <see cref="LightBuffer"/>, which passes bind whole.</summary>
    public ulong LightBytes => (ulong)(Unsafe.SizeOf<SdfLightGpu>() * LightCapacity);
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

        _field.Set(CollectionsMarshal.AsSpan(scene.Shapes));
        ShapeCount = _field.Count;
        LightCount = scene.Lights.Count;
        EnsureShapeCapacity(ShapeCount);
        if (ShapeCount > 0) _renderer.UpdateBuffer(ShapeBuffer, 0, _field.Shapes);
        EnsureLightCapacity(LightCount);
        for (var i = 0; i < LightCount; i++) _lights[i] = Pack(scene.Lights[i]);
        if (LightCount > 0) _renderer.UpdateBuffer<SdfLightGpu>(LightBuffer, 0, _lights.AsSpan(0, LightCount));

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
        _uploaded = true;
    }

    /// <summary>Doubles the shape buffer until it holds <paramref name="count"/> shapes. The old
    /// buffer is released once the work already submitted with it completes, and the bind groups
    /// over it age out of the cache, since a group over the new buffer has a different key.</summary>
    private void EnsureShapeCapacity(int count)
    {
        if (count <= ShapeCapacity) return;
        var capacity = ShapeCapacity;
        while (capacity < count) capacity *= 2;
        var buffer = CreateShapeBuffer(capacity);
        _renderer.DestroyBuffer(ShapeBuffer);
        ShapeBuffer = buffer;
        ShapeCapacity = capacity;
    }

    private BufferHandle CreateShapeBuffer(int capacity) => _renderer.CreateBuffer(new BufferDesc(
        "SdfShapes", (ulong)(Unsafe.SizeOf<SdfShapeGpu>() * capacity), BufferUsage.Storage | BufferUsage.CopyDst));

    /// <summary>Doubles the light buffer, and its CPU staging, until it holds <paramref name="count"/> lights.</summary>
    private void EnsureLightCapacity(int count)
    {
        if (count <= LightCapacity) return;
        var capacity = LightCapacity;
        while (capacity < count) capacity *= 2;
        var buffer = CreateLightBuffer(capacity);
        _renderer.DestroyBuffer(LightBuffer);
        LightBuffer = buffer;
        LightCapacity = capacity;
        _lights = new SdfLightGpu[capacity];
    }

    private BufferHandle CreateLightBuffer(int capacity) => _renderer.CreateBuffer(new BufferDesc(
        "SdfLights", (ulong)(Unsafe.SizeOf<SdfLightGpu>() * capacity), BufferUsage.Storage | BufferUsage.CopyDst));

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
        _renderer.DestroyBuffer(ShapeBuffer);
        _renderer.DestroyBuffer(LightBuffer);
    }
}
