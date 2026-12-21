using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Mirror of <c>FogUniforms</c> in Common/fogUniforms.slang, shared by both fog integrations.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FogUniformsGpu
{
    public Vector4 ColorDensity;
    public Vector4 HeightDistance;
    public Vector4 Scattering;
    public Vector4 Albedo;
    public Vector4 Floor;
    public Vector4 Froxels;
    public Vector4 Jitter;
    public Vector4 Screen;
    public Vector4 CameraPos;
    public Vector4 PreviousCameraPos;
    public Matrix4x4 InvViewProj;
    public Matrix4x4 PreviousViewProj;
    public Matrix4x4 PreviousInvViewProj;
}

/// <summary>Mirror of <c>FogVolume</c> in Common/fogMedium.slang.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FogVolumeGpu
{
    public Matrix4x4 InverseTransform;
    public Vector4 AlbedoDensity;
}

/// <summary>What a fog integration needs from the frame before it declares a pass.</summary>
internal readonly record struct FogInputs(
    PbrFog Settings, GraphTexture Source, FrameLightingData Lighting, ShadowFrameData Shadows, LightGridFrameData LightGrid);

/// <summary>The medium every fog integration lights: the scene's validated settings and local
/// volumes, their GPU buffers and the lighting group, owned by one feature.</summary>
internal sealed class FogMedium(PbrContext ctx) : IDisposable
{
    private readonly FogVolumeGpu[] _volumes = new FogVolumeGpu[PbrFogVolume.MaxPerScene];
    private readonly GraphBinding[] _lightingBindings = new GraphBinding[5];
    private BufferHandle _uniformBuffer;
    private BufferHandle _volumeBuffer;

    public static ulong UniformBytes => (ulong)Unsafe.SizeOf<FogUniformsGpu>();
    public static ulong VolumeBytes => (ulong)(Unsafe.SizeOf<FogVolumeGpu>() * PbrFogVolume.MaxPerScene);

    public int VolumeCount { get; private set; }

    public void Reset() => VolumeCount = 0;

    /// <summary>The frame's fog inputs, or false when the scene asks for another integration, has
    /// no fog, or the frame lacks the scene color or lighting it is drawn over.</summary>
    /// <exception cref="ArgumentException">Too many local volumes, or one whose transform is not
    /// finite, affine and invertible.</exception>
    public bool TryBegin(in FrameContext frame, PbrFogIntegration integration, out FogInputs inputs)
    {
        VolumeCount = 0;
        inputs = default;
        var settings = ctx.Scene.Fog;
        if (!settings.Enabled || settings.Integration != integration) return false;
        if (!frame.Blackboard.TryGet(PbrResults.SceneColor, out var source)) return false;
        if (!frame.Blackboard.TryGet(FrameLightingData.Key, out var lighting)) return false;
        PackVolumes();
        EnsureBuffers();
        ctx.Targets.Ensure(PbrTargets.FogColor, ctx.FrameTarget(PbrTargets.HdrFormat));
        inputs = new FogInputs(settings, source, lighting,
            frame.Blackboard.GetOrDefault(ShadowFrameData.Key, ctx.Fallbacks.Shadows(frame.Graph)),
            frame.Blackboard.GetOrDefault(LightGridFrameData.Key, ctx.Fallbacks.LightGrid(frame.Graph)));
        return true;
    }

    /// <summary>The medium's uniforms, sanitized; integration-specific fields are left zero.</summary>
    public FogUniformsGpu Uniforms(PbrFog settings)
    {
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
        _lightingBindings[3] = GraphBinding.TrackedBuffer(3, inputs.LightGrid.Masks, 0, inputs.LightGrid.BufferBytes);
        _lightingBindings[4] = GraphBinding.TrackedBuffer(9, inputs.Lighting.Lights, 0, inputs.Lighting.LightBytes);
        return _lightingBindings;
    }

    /// <summary>Loads a fog program and checks the CPU mirrors against its reflection.</summary>
    public static ShaderProgramDesc Load(EnginePrograms shaders, string name, bool volumes)
    {
        var program = shaders.Load(name);
        var uniforms = default(FogUniformsGpu);
        ShaderMirror.Uniform(program, "fog", ref uniforms)
            .Field("colorDensity", ref uniforms.ColorDensity)
            .Field("heightDistance", ref uniforms.HeightDistance)
            .Field("scattering", ref uniforms.Scattering)
            .Field("albedo", ref uniforms.Albedo)
            .Field("floor", ref uniforms.Floor)
            .Field("froxels", ref uniforms.Froxels)
            .Field("jitter", ref uniforms.Jitter)
            .Field("screen", ref uniforms.Screen)
            .Field("cameraPos", ref uniforms.CameraPos)
            .Field("previousCameraPos", ref uniforms.PreviousCameraPos)
            .Field("invViewProj", ref uniforms.InvViewProj)
            .Field("previousViewProj", ref uniforms.PreviousViewProj)
            .Field("previousInvViewProj", ref uniforms.PreviousInvViewProj)
            .End();
        if (!volumes) return program;
        // Common/fogMedium.slang declares the volumes and lights them with the frame's lights.
        UniformLayoutValidator.ValidateFrame(program);
        var volume = default(FogVolumeGpu);
        ShaderMirror.Storage(program, "fogVolumes", ref volume)
            .Field("inverseTransform", ref volume.InverseTransform)
            .Field("albedoDensity", ref volume.AlbedoDensity)
            .End();
        return program;
    }

    private void PackVolumes()
    {
        var volumes = ctx.Scene.FogVolumes;
        if (volumes.Count > PbrFogVolume.MaxPerScene)
            throw new ArgumentException($"Fog supports at most {PbrFogVolume.MaxPerScene} local volumes.");
        foreach (var volume in volumes)
        {
            if (!IsFinite(volume.Transform) || volume.Transform.M14 != 0 || volume.Transform.M24 != 0
                || volume.Transform.M34 != 0 || volume.Transform.M44 != 1
                || !Matrix4x4.Invert(volume.Transform, out var inverse) || !IsFinite(inverse))
            {
                VolumeCount = 0;
                throw new ArgumentException("A fog volume transform must be finite, affine and invertible.");
            }
            _volumes[VolumeCount++] = new FogVolumeGpu
            {
                InverseTransform = inverse,
                AlbedoDensity = new Vector4(Vector3.Min(FinitePositive(volume.Albedo), Vector3.One), FinitePositive(volume.Density)),
            };
        }
    }

    private void EnsureBuffers()
    {
        if (_uniformBuffer.IsValid) return;
        _uniformBuffer = ctx.Renderer.CreateBuffer(new BufferDesc("PbrFogUniforms", UniformBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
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
