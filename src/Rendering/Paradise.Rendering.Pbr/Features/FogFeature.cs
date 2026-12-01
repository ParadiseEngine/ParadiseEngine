using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Integrates height and local fog extinction with shadowed direct-light scattering.</summary>
/// <remarks>Marches every pixel's ray, or with <see cref="PbrFogIntegration.Froxels"/> lights a
/// camera-aligned grid in compute, accumulates it front to back and reads it once per pixel.</remarks>
public sealed class FogFeature : IRenderFeature
{
    public const int MaxVolumes = 16;
    private const int MaxFroxels = 512;
    private const float MaxTemporalBlend = 0.98f;
    private const float DefaultTemporalBlend = 0.9f;
    private const uint FroxelWorkgroup = 8;
    private const uint JitterSequence = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct FogUniforms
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

    [StructLayout(LayoutKind.Sequential)]
    private struct FogVolumeGpu
    {
        public Matrix4x4 InverseTransform;
        public Vector4 AlbedoDensity;
    }

    /// <summary>The camera and grid one froxel frame was lit with: what the next frame reprojects
    /// its cells into, and what must match for that history to mean anything.</summary>
    private readonly record struct FroxelView(
        PbrScene? Scene, ulong HistoryVersion, PbrFroxelGrid Grid, float Start, float End,
        Matrix4x4 ViewProjection, Matrix4x4 InverseViewProjection, Vector3 Eye, bool Perspective)
    {
        public bool SameGrid(in FroxelView other) =>
            ReferenceEquals(Scene, other.Scene) && HistoryVersion == other.HistoryVersion
            && Grid == other.Grid && Start == other.Start && End == other.End;
    }

    private readonly PbrContext _ctx;
    private readonly FogVolumeGpu[] _volumes = new FogVolumeGpu[MaxVolumes];
    private readonly GraphBinding[] _lightingBindings = new GraphBinding[4];
    private BufferHandle _uniformBuffer;
    private BufferHandle _volumeBuffer;

    private PipelineHandle _marchPipeline;
    private BindGroupLayoutDesc? _marchLayout;
    private BindGroupLayoutDesc? _marchLightingLayout;

    private ComputePipelineHandle _scatterPipeline;
    private ComputePipelineHandle _accumulatePipeline;
    private PipelineHandle _applyPipeline;
    private BindGroupLayoutDesc? _scatterLayout;
    private BindGroupLayoutDesc? _scatterLightingLayout;
    private BindGroupLayoutDesc? _accumulateLayout;
    private BindGroupLayoutDesc? _applyLayout;

    private FroxelView _history;
    private FroxelView _current;
    private bool _historyValid;
    private bool _froxelsRecorded;
    private int _writeIndex;
    private uint _jitterIndex;

    internal FogFeature(PbrContext ctx)
    {
        _ctx = ctx;
    }

    public FeatureDefinition Definition => PbrFeatures.Fog;
    public FrameRequirements Requires => FrameRequirements.None;
    public int VolumeCount { get; private set; }

    /// <summary>Whether this frame's froxels blended in the previous frame's, reprojected.</summary>
    public bool HistoryReady { get; private set; }

    public void Resize(uint width, uint height)
    {
        if (_marchPipeline.IsValid || _applyPipeline.IsValid) EnsureTarget();
    }

    public void OnEnabledChanged(bool enabled)
    {
        VolumeCount = 0;
        HistoryReady = false;
        _historyValid = false;
        if (!enabled) ReleaseFroxelTargets();
    }

    private void EnsureTarget() => _ctx.Targets.Ensure(PbrTargets.FogColor, _ctx.FrameTarget(PbrTargets.HdrFormat));

    private void EnsureBuffers()
    {
        if (_uniformBuffer.IsValid) return;
        _uniformBuffer = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrFogUniforms", (ulong)Unsafe.SizeOf<FogUniforms>(),
            BufferUsage.Uniform | BufferUsage.CopyDst));
        _volumeBuffer = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrFogVolumes", (ulong)(Unsafe.SizeOf<FogVolumeGpu>() * MaxVolumes),
            BufferUsage.Storage | BufferUsage.CopyDst));
    }

    private void EnsureMarchResources()
    {
        if (_marchPipeline.IsValid) return;
        var program = LoadChecked("Shaders.fog", volumes: true);
        _marchLayout = ShaderPrograms.FindGroup(program, 0);
        _marchLightingLayout = ShaderPrograms.FindGroup(program, 1);
        _marchPipeline = _ctx.Renderer.CreatePipeline(program, PbrTargets.HdrFormat);
    }

    private void EnsureFroxelResources()
    {
        if (_applyPipeline.IsValid) return;
        var scatter = LoadChecked("Shaders.fogScatter", volumes: true);
        var accumulate = LoadChecked("Shaders.fogAccumulate", volumes: false);
        var apply = LoadChecked("Shaders.fogApply", volumes: false);
        _scatterLayout = ShaderPrograms.FindGroup(scatter, 0);
        _scatterLightingLayout = ShaderPrograms.FindGroup(scatter, 1);
        _accumulateLayout = ShaderPrograms.FindGroup(accumulate, 0);
        _applyLayout = ShaderPrograms.FindGroup(apply, 0);
        _scatterPipeline = _ctx.Renderer.CreateComputePipeline(scatter);
        _accumulatePipeline = _ctx.Renderer.CreateComputePipeline(accumulate);
        _applyPipeline = _ctx.Renderer.CreatePipeline(apply, PbrTargets.HdrFormat);
    }

    private static ShaderProgramDesc LoadChecked(string name, bool volumes)
    {
        var program = ShaderPrograms.Load(name);
        var uniforms = default(FogUniforms);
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
        var volume = default(FogVolumeGpu);
        ShaderMirror.Storage(program, "fogVolumes", ref volume)
            .Field("inverseTransform", ref volume.InverseTransform)
            .Field("albedoDensity", ref volume.AlbedoDensity)
            .End();
        return program;
    }

    public void Setup(in FrameContext frame)
    {
        VolumeCount = 0;
        HistoryReady = false;
        _froxelsRecorded = false;
        var settings = _ctx.Scene.Fog;
        if (!settings.Enabled) ReleaseFroxelTargets();
        if (!settings.Enabled || !frame.Blackboard.TryGet(PbrResults.SceneColor, out var source)) return;
        if (!frame.Blackboard.TryGet(FrameLightingData.Key, out var lighting)) return;
        var shadows = frame.Blackboard.GetOrDefault(ShadowFrameData.Key, _ctx.Fallbacks.Shadows(frame.Graph));
        var lightGrid = frame.Blackboard.GetOrDefault(LightGridFrameData.Key, _ctx.Fallbacks.LightGrid(frame.Graph));
        PackVolumes();
        EnsureBuffers();
        EnsureTarget();
        var froxels = settings.Integration == PbrFogIntegration.Froxels;
        var uniforms = MediumUniforms(settings);
        if (froxels) FroxelUniforms(settings, ref uniforms);
        else ReleaseFroxelTargets();
        _ctx.Renderer.UpdateBuffer<FogUniforms>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        if (VolumeCount > 0) _ctx.Renderer.UpdateBuffer<FogVolumeGpu>(_volumeBuffer, 0, _volumes.AsSpan(0, VolumeCount));
        var output = frame.Graph.Texture(PbrTargets.FogColor);
        if (froxels) AddFroxelPasses(frame.Graph, source, output, lighting, shadows, lightGrid);
        else AddMarchPass(frame.Graph, source, output, lighting, shadows, lightGrid);
        frame.Blackboard.Advance(PbrResults.SceneColor, source, output);
    }

    private void PackVolumes()
    {
        if (_ctx.Scene.FogVolumes.Count > MaxVolumes)
            throw new ArgumentException($"Fog supports at most {MaxVolumes} local volumes.");
        foreach (var volume in _ctx.Scene.FogVolumes)
        {
            if (!IsFinite(volume.Transform) || volume.Transform.M14 != 0 || volume.Transform.M24 != 0
                || volume.Transform.M34 != 0 || volume.Transform.M44 != 1
                || !Matrix4x4.Invert(volume.Transform, out var inverse) || !IsFinite(inverse))
                throw new ArgumentException("A fog volume transform must be finite, affine and invertible.");
            _volumes[VolumeCount++] = new FogVolumeGpu
            {
                InverseTransform = inverse,
                AlbedoDensity = new Vector4(Vector3.Min(FinitePositive(volume.Albedo), Vector3.One), FinitePositive(volume.Density)),
            };
        }
    }

    private FogUniforms MediumUniforms(PbrFog settings)
    {
        var maxDistance = MathF.Max(FinitePositive(settings.MaxDistance), 0.001f);
        return new FogUniforms
        {
            ColorDensity = new Vector4(FinitePositive(settings.Color), FinitePositive(settings.Density)),
            HeightDistance = new Vector4(float.IsFinite(settings.BaseHeight) ? settings.BaseHeight : 0f,
                FinitePositive(settings.HeightFalloff), MathF.Min(FinitePositive(settings.StartDistance), maxDistance), maxDistance),
            Scattering = new Vector4(Math.Clamp(settings.Steps, 1, 128),
                float.IsFinite(settings.Anisotropy) ? Math.Clamp(settings.Anisotropy, -0.95f, 0.95f) : 0f,
                settings.LightScattering ? 1f : 0f, VolumeCount),
            Albedo = new Vector4(Vector3.Min(FinitePositive(settings.Albedo), Vector3.One), IsPerspective(_ctx.Projection) ? 1f : 0f),
            Floor = settings.FloorHeight is { } floor && float.IsFinite(floor) ? new Vector4(floor, 1f, 0f, 0f) : default,
        };
    }

    private void FroxelUniforms(PbrFog settings, ref FogUniforms uniforms)
    {
        var grid = new PbrFroxelGrid(
            Math.Clamp(settings.Froxels.Width, 1, MaxFroxels),
            Math.Clamp(settings.Froxels.Height, 1, MaxFroxels),
            Math.Clamp(settings.Froxels.Depth, 1, MaxFroxels));
        var blend = float.IsFinite(settings.TemporalBlend)
            ? Math.Clamp(settings.TemporalBlend, 0f, MaxTemporalBlend) : DefaultTemporalBlend;
        var viewProjection = _ctx.ViewProjection;
        _current = new FroxelView(_ctx.Scene, _ctx.Scene.TemporalHistoryVersion, grid,
            uniforms.HeightDistance.Z, uniforms.HeightDistance.W, viewProjection,
            Matrix4x4.Invert(viewProjection, out var inverse) ? inverse : Matrix4x4.Identity,
            _ctx.Scene.Camera.Position, uniforms.Albedo.W > 0.5f);
        HistoryReady = blend > 0f && _historyValid && _current.SameGrid(_history);
        EnsureFroxelResources();
        EnsureFroxelTargets(grid);

        var jitter = blend > 0f ? FroxelJitter(_jitterIndex) : new Vector3(0.5f);
        uniforms.Froxels = new Vector4(grid.Width, grid.Height, grid.Depth, HistoryReady ? blend : 0f);
        uniforms.Jitter = new Vector4(jitter, 0f);
        uniforms.Screen = new Vector4(_ctx.Width, _ctx.Height, _history.Perspective ? 1f : 0f, 0f);
        uniforms.CameraPos = new Vector4(_current.Eye, 0f);
        uniforms.PreviousCameraPos = new Vector4(_history.Eye, 0f);
        uniforms.InvViewProj = _current.InverseViewProjection;
        uniforms.PreviousViewProj = _history.ViewProjection;
        uniforms.PreviousInvViewProj = _history.InverseViewProjection;
    }

    /// <summary>Where in its cell every froxel samples this frame.</summary>
    /// <remarks>Each axis visits the centres of all sixteen strata of the cell, in its own order, so
    /// the blended history averages the whole cell rather than leaning toward one corner.</remarks>
    internal static Vector3 FroxelJitter(uint index)
    {
        var sample = index % JitterSequence;
        return new Vector3(Stratum((uint)(AntiAliasingMath.Halton(sample, 2) * JitterSequence)),
            Stratum(sample * 7 + 3), Stratum(sample * 11 + 9));
    }

    private static float Stratum(uint slot) => (slot % JitterSequence + 0.5f) / JitterSequence;

    private void EnsureFroxelTargets(PbrFroxelGrid grid)
    {
        var desc = new TextureDesc(null, (uint)grid.Width, (uint)grid.Height, (uint)grid.Depth, 1, 1,
            TextureDimension.D3, PbrTargets.HdrFormat, TextureUsage.TextureBinding | TextureUsage.StorageBinding);
        foreach (var name in PbrTargets.FogScattering) _ctx.Targets.Ensure(name, desc);
        _ctx.Targets.Ensure(PbrTargets.FogIntegrated, desc);
    }

    private void ReleaseFroxelTargets()
    {
        foreach (var name in PbrTargets.FogScattering) _ctx.Targets.Release(name);
        _ctx.Targets.Release(PbrTargets.FogIntegrated);
    }

    private void AddMarchPass(FrameGraph graph, GraphTexture source, GraphTexture output,
        in FrameLightingData lighting, in ShadowFrameData shadows, in LightGridFrameData lightGrid)
    {
        EnsureMarchResources();
        graph.AddRasterPass("Fog.Integrate", RenderPassEvent.AfterTransparent, 50)
            .Color(0, output, LoadOp.Clear, clear: new ColorRgba(0, 0, 0, 0))
            .BindGroup(0, "PbrFog", _marchLayout!,
            [
                GraphBinding.Texture(0, source),
                GraphBinding.Sampler(1, _ctx.LinearClampSampler),
                GraphBinding.Texture(2, graph.Texture(PbrTargets.Depth)),
                GraphBinding.Buffer(3, _uniformBuffer, 0, (ulong)Unsafe.SizeOf<FogUniforms>()),
                GraphBinding.Buffer(4, _volumeBuffer, 0, (ulong)(Unsafe.SizeOf<FogVolumeGpu>() * MaxVolumes)),
            ])
            .BindGroup(1, "PbrFogLighting", _marchLightingLayout!, LightingBindings(lighting, shadows, lightGrid))
            .Record(this, RecordMarch);
    }

    private void AddFroxelPasses(FrameGraph graph, GraphTexture source, GraphTexture output,
        in FrameLightingData lighting, in ShadowFrameData shadows, in LightGridFrameData lightGrid)
    {
        var history = graph.Texture(PbrTargets.FogScattering[1 - _writeIndex]);
        var scattering = graph.Texture(PbrTargets.FogScattering[_writeIndex]);
        var integrated = graph.Texture(PbrTargets.FogIntegrated);
        var uniformBytes = (ulong)Unsafe.SizeOf<FogUniforms>();
        graph.AddComputePass("Fog.Froxels.Scatter", RenderPassEvent.AfterTransparent, 48)
            // Its grid is also the next frame's history.
            .NeverCull()
            .BindGroup(0, "PbrFogScatter", _scatterLayout!,
            [
                GraphBinding.Texture(0, history),
                GraphBinding.Sampler(1, _ctx.LinearClampSampler),
                GraphBinding.StorageTexture(2, scattering),
                GraphBinding.Buffer(3, _uniformBuffer, 0, uniformBytes),
                GraphBinding.Buffer(4, _volumeBuffer, 0, (ulong)(Unsafe.SizeOf<FogVolumeGpu>() * MaxVolumes)),
            ])
            .BindGroup(1, "PbrFogScatterLighting", _scatterLightingLayout!, LightingBindings(lighting, shadows, lightGrid))
            .Record(this, RecordScatter);
        graph.AddComputePass("Fog.Froxels.Accumulate", RenderPassEvent.AfterTransparent, 49)
            .BindGroup(0, "PbrFogAccumulate", _accumulateLayout!,
            [
                GraphBinding.Texture(0, scattering),
                GraphBinding.StorageTexture(2, integrated),
                GraphBinding.Buffer(3, _uniformBuffer, 0, uniformBytes),
            ])
            .Record(this, RecordAccumulate);
        graph.AddRasterPass("Fog.Froxels.Apply", RenderPassEvent.AfterTransparent, 50)
            .Color(0, output, LoadOp.Clear, clear: new ColorRgba(0, 0, 0, 0))
            .BindGroup(0, "PbrFogApply", _applyLayout!,
            [
                GraphBinding.Texture(0, source),
                GraphBinding.Sampler(1, _ctx.LinearClampSampler),
                GraphBinding.Texture(2, graph.Texture(PbrTargets.Depth)),
                GraphBinding.Buffer(3, _uniformBuffer, 0, uniformBytes),
                GraphBinding.Texture(4, integrated),
            ])
            .Record(this, RecordApply);
    }

    private ReadOnlySpan<GraphBinding> LightingBindings(in FrameLightingData lighting, in ShadowFrameData shadows, in LightGridFrameData lightGrid)
    {
        _lightingBindings[0] = GraphBinding.TrackedBuffer(0, lighting.Uniforms, 0, lighting.BufferBytes);
        _lightingBindings[1] = GraphBinding.TextureArray(1, shadows.Atlas);
        _lightingBindings[2] = GraphBinding.Sampler(2, shadows.Sampler);
        _lightingBindings[3] = GraphBinding.TrackedBuffer(3, lightGrid.Masks, 0, lightGrid.BufferBytes);
        return _lightingBindings;
    }

    private static float FinitePositive(float value) => float.IsFinite(value) ? MathF.Max(value, 0f) : 0f;

    private static Vector3 FinitePositive(Vector3 value) =>
        new(FinitePositive(value.X), FinitePositive(value.Y), FinitePositive(value.Z));

    private static bool IsPerspective(in Matrix4x4 projection) => MathF.Abs(projection.M44) < 1e-6f;

    private static bool IsFinite(Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
        && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
        && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
        && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

    private static uint Workgroups(int cells) => ((uint)cells + FroxelWorkgroup - 1) / FroxelWorkgroup;

    private static void RecordMarch(FogFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetPipeline(self._marchPipeline);
        pass.SetBindGroup(0);
        pass.SetBindGroup(1);
        pass.Encoder.Draw(new DrawCommand(3, 1, 0, 0));
    }

    private static void RecordScatter(FogFeature self, ref PassRecording pass, int _)
    {
        var grid = self._current.Grid;
        pass.Encoder.SetComputePipeline(self._scatterPipeline);
        pass.SetBindGroup(0);
        pass.SetBindGroup(1);
        pass.Encoder.Dispatch(new DispatchCommand(Workgroups(grid.Width), Workgroups(grid.Height), (uint)grid.Depth));
        self._froxelsRecorded = true;
    }

    private static void RecordAccumulate(FogFeature self, ref PassRecording pass, int _)
    {
        var grid = self._current.Grid;
        pass.Encoder.SetComputePipeline(self._accumulatePipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand(Workgroups(grid.Width), Workgroups(grid.Height), 1));
    }

    private static void RecordApply(FogFeature self, ref PassRecording pass, int _) =>
        Fullscreen.Record(ref pass, self._applyPipeline);

    /// <summary>The froxel grid this frame wrote becomes the next frame's history only if the GPU ran it.</summary>
    public void EndFrame(bool submitted)
    {
        if (!submitted) return;
        if (!_froxelsRecorded)
        {
            _historyValid = false;
            return;
        }
        _history = _current;
        _historyValid = true;
        _writeIndex = 1 - _writeIndex;
        _jitterIndex++;
    }

    public void Dispose()
    {
        var renderer = _ctx.Renderer;
        if (_marchPipeline.IsValid) renderer.DestroyPipeline(_marchPipeline);
        if (_applyPipeline.IsValid)
        {
            renderer.DestroyComputePipeline(_scatterPipeline);
            renderer.DestroyComputePipeline(_accumulatePipeline);
            renderer.DestroyPipeline(_applyPipeline);
        }
        if (!_uniformBuffer.IsValid) return;
        renderer.DestroyBuffer(_uniformBuffer);
        renderer.DestroyBuffer(_volumeBuffer);
    }
}
