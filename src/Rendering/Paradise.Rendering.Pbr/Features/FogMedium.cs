using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>What a fog integration needs from the frame before it declares a pass.</summary>
internal readonly record struct FogInputs(
    PbrFog Settings, GraphTexture Source, FrameLightingData Lighting, ShadowFrameData Shadows, LightGridFrameData LightGrid);

/// <summary>The medium every fog integration lights: the scene's validated settings and local
/// volumes, their GPU buffers and the lighting group, owned by one feature.</summary>
/// <remarks>A frame holds the scene's first volumes up to <see cref="PbrRenderer.FogVolumeBudget"/> and leaves their
/// boxes on <see cref="PbrContext.FogVolumes"/> for light culling to bin (#621): a froxel for the froxel integration,
/// whose cells sample points, and a screen tile for the march, whose pixels clip whole rays.</remarks>
internal sealed class FogMedium(PbrContext ctx) : IDisposable
{
    /// <summary>The volumes the buffer holds before it first grows: all a scene held before #621.</summary>
    internal const int InitialVolumes = 16;

    private FogVolumeGpu[] _volumes = new FogVolumeGpu[InitialVolumes];
    private readonly GraphBinding[] _lightingBindings = new GraphBinding[5];
    private BufferHandle _uniformBuffer;
    private BufferHandle _volumeBuffer;
    private int _bufferCapacity;
    private int _packed;

    public static ulong UniformBytes => (ulong)Unsafe.SizeOf<FogUniformsGpu>();

    /// <summary>The volume buffer's size, which changes only when it grows.</summary>
    public ulong VolumeBytes => (ulong)(Unsafe.SizeOf<FogVolumeGpu>() * _bufferCapacity);

    /// <summary>Volumes the buffer holds; it starts at <see cref="InitialVolumes"/> and doubles, never shrinks.</summary>
    public int VolumeCapacity => _bufferCapacity;

    public int VolumeCount { get; private set; }

    public void Reset()
    {
        VolumeCount = 0;
        _packed = 0;
    }

    /// <summary>Packs the frame's local volumes, before any feature sets up, where the scene asks for this
    /// integration: light culling bins them before the fog sets up.</summary>
    /// <exception cref="ArgumentException">A volume whose transform is not finite, affine and invertible.</exception>
    public void Prepare(PbrFogIntegration integration)
    {
        VolumeCount = 0;
        _packed = 0;
        var settings = ctx.Scene.Fog;
        if (!settings.Enabled || settings.Integration != integration) return;
        PackVolumes(integration == PbrFogIntegration.RayMarch);
    }

    /// <summary>The frame's fog inputs, or false when the scene asks for another integration, has
    /// no fog, or the frame lacks the scene color or lighting it is drawn over.</summary>
    public bool TryBegin(in FrameContext frame, PbrFogIntegration integration, out FogInputs inputs)
    {
        VolumeCount = 0;
        inputs = default;
        var settings = ctx.Scene.Fog;
        if (!settings.Enabled || settings.Integration != integration) return false;
        if (!frame.Blackboard.TryGet(PbrResults.SceneColor, out var source)) return false;
        if (!frame.Blackboard.TryGet(FrameLightingData.Key, out var lighting)) return false;
        VolumeCount = _packed;
        EnsureBuffers();
        ctx.Targets.Ensure(PbrTargets.FogColor, ctx.RenderSizeTarget(PbrTargets.HdrFormat));
        inputs = new FogInputs(settings, source, lighting,
            frame.Blackboard.GetOrDefault(ShadowFrameData.Key, ctx.Fallbacks.Shadows(frame.Graph)),
            frame.Blackboard.GetOrDefault(LightGridFrameData.Key, ctx.Fallbacks.LightGrid(frame.Graph)));
        return true;
    }

    /// <summary>The medium's uniforms, sanitized; integration-specific fields are left zero.</summary>
    public FogUniformsGpu Uniforms(in FogInputs inputs)
    {
        var settings = inputs.Settings;
        // The volumes' sets, where light culling binned them in this frame; elsewhere every volume is walked.
        var sets = VolumeCount > 0 ? inputs.LightGrid.FogVolumes : default;
        var maxDistance = MathF.Max(FinitePositive(settings.MaxDistance), 0.001f);
        return new FogUniformsGpu
        {
            ColorDensity = new Vector4(FinitePositive(settings.Color), FinitePositive(settings.Density)),
            HeightDistance = new Vector4(float.IsFinite(settings.BaseHeight) ? settings.BaseHeight : 0f,
                FinitePositive(settings.HeightFalloff), MathF.Min(FinitePositive(settings.StartDistance), maxDistance), maxDistance),
            Scattering = new Vector4(Math.Clamp(settings.Steps, 1, 128),
                float.IsFinite(settings.Anisotropy) ? Math.Clamp(settings.Anisotropy, -0.95f, 0.95f) : 0f,
                settings.LightScattering ? 1f : 0f, VolumeCount),
            Albedo = new Vector4(Vector3.Min(FinitePositive(settings.Albedo), Vector3.One), IsPerspective(ctx.Projection) ? 1f : 0f),
            Floor = settings.FloorHeight is { } floor && float.IsFinite(floor) ? new Vector4(floor, 1f, 0f, 0f) : default,
            VolumeRecords = (uint)sets.FirstRecord,
            VolumeLists = sets.HasLists ? 1u : 0u,
        };
    }

    public void Upload(in FogUniformsGpu uniforms)
    {
        ctx.Renderer.UpdateBuffer<FogUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(in uniforms, 1));
        if (VolumeCount > 0) ctx.Renderer.UpdateBuffer<FogVolumeGpu>(_volumeBuffer, 0, _volumes.AsSpan(0, VolumeCount));
    }

    public GraphBinding UniformBinding(uint binding) => GraphBinding.Buffer(binding, _uniformBuffer, 0, UniformBytes);

    public GraphBinding VolumeBinding(uint binding) => GraphBinding.Buffer(binding, _volumeBuffer, 0, VolumeBytes);

    /// <summary>Group 1 of a program that lights the medium: frame uniforms and lights, the shadow atlas and the light grid.</summary>
    public ReadOnlySpan<GraphBinding> LightingBindings(in FogInputs inputs)
    {
        _lightingBindings[0] = GraphBinding.TrackedBuffer(0, inputs.Lighting.Uniforms, 0, inputs.Lighting.BufferBytes);
        _lightingBindings[1] = GraphBinding.TextureArray(1, inputs.Shadows.Atlas);
        _lightingBindings[2] = GraphBinding.Sampler(2, inputs.Shadows.Sampler);
        _lightingBindings[3] = GraphBinding.TrackedBuffer(3, inputs.LightGrid.Lists, 0, inputs.LightGrid.BufferBytes);
        _lightingBindings[4] = GraphBinding.TrackedBuffer(9, inputs.Lighting.Lights, 0, inputs.Lighting.LightBytes);
        return _lightingBindings;
    }

    /// <summary>Loads a fog program and checks the CPU mirrors against its reflection.</summary>
    public static ShaderProgramDesc Load(EnginePrograms shaders, string name, bool volumes)
    {
        var program = shaders.Load(name);
        ShaderStruct.VerifyUniform<FogUniformsGpu>(program, "fog");
        if (!volumes) return program;
        // Common/fogMedium.slang declares the volumes and lights them with the frame's lights.
        UniformLayoutValidator.ValidateFrame(program);
        ShaderStruct.VerifyStorage<FogVolumeGpu>(program, "fogVolumes");
        return program;
    }

    /// <summary>The scene's first volumes up to the budget, slot i the i-th, with their boxes left for light culling
    /// and the rest counted.</summary>
    private void PackVolumes(bool columns)
    {
        var volumes = ctx.Scene.FogVolumes;
        var count = Math.Min(volumes.Count, ctx.FogVolumeBudget);
        if (count > _volumes.Length)
        {
            var capacity = _volumes.Length;
            while (capacity < count) capacity *= 2;
            _volumes = new FogVolumeGpu[capacity];
        }
        for (var i = 0; i < count; i++)
        {
            var volume = volumes[i];
            if (!IsFinite(volume.Transform) || volume.Transform.M14 != 0 || volume.Transform.M24 != 0
                || volume.Transform.M34 != 0 || volume.Transform.M44 != 1
                || !Matrix4x4.Invert(volume.Transform, out var inverse) || !IsFinite(inverse))
                throw new ArgumentException("A fog volume transform must be finite, affine and invertible.");
            _volumes[i] = new FogVolumeGpu
            {
                InverseTransform = inverse,
                AlbedoDensity = new Vector4(Vector3.Min(FinitePositive(volume.Albedo), Vector3.One), FinitePositive(volume.Density)),
            };
        }
        var boxes = ctx.FogVolumes;
        for (var i = 0; i < count; i++) boxes.Add(volumes[i].Transform);
        boxes.Columns = columns;
        boxes.PastBudget = volumes.Count - count;
        boxes.Dropped = volumes.Count - count;
        _packed = count;
    }

    /// <summary>Creates the buffers, and replaces the volumes' with a larger one where the frame holds more than it
    /// does: before any pass of the frame binds it, while work already submitted keeps the old one alive.</summary>
    private void EnsureBuffers()
    {
        if (!_uniformBuffer.IsValid)
            _uniformBuffer = ctx.Renderer.CreateBuffer(new BufferDesc("PbrFogUniforms", UniformBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
        if (_bufferCapacity == _volumes.Length) return;
        if (_volumeBuffer.IsValid) ctx.Renderer.DestroyBuffer(_volumeBuffer);
        _bufferCapacity = _volumes.Length;
        _volumeBuffer = ctx.Renderer.CreateBuffer(new BufferDesc("PbrFogVolumes", VolumeBytes, BufferUsage.Storage | BufferUsage.CopyDst));
    }

    private static float FinitePositive(float value) => float.IsFinite(value) ? MathF.Max(value, 0f) : 0f;

    private static Vector3 FinitePositive(Vector3 value) =>
        new(FinitePositive(value.X), FinitePositive(value.Y), FinitePositive(value.Z));

    private static bool IsPerspective(in Matrix4x4 projection) => MathF.Abs(projection.M44) < 1e-6f;

    private static bool IsFinite(in Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
        && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
        && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
        && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

    public void Dispose()
    {
        if (!_uniformBuffer.IsValid) return;
        ctx.Renderer.DestroyBuffer(_uniformBuffer);
        ctx.Renderer.DestroyBuffer(_volumeBuffer);
    }
}
