using System.Numerics;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Integrates fog in a camera-aligned froxel grid, for scenes whose
/// <see cref="PbrFog.Integration"/> is <see cref="PbrFogIntegration.Froxels"/>, the default.</summary>
/// <remarks>Compute lights the grid and accumulates it front to back; each pixel reads it once, so
/// the cost follows the grid rather than the resolution. Each frame blends with the previous grid,
/// reprojected. Shares the <c>rendering.fog</c> switch with <see cref="RayMarchFogFeature"/>.</remarks>
public sealed class FroxelFogFeature : IRenderFeature, IEngineProgramUser
{
    private const int MaxFroxels = 512;
    private const float MaxTemporalBlend = 0.98f;
    private const float DefaultTemporalBlend = 0.9f;
    private const uint Workgroup = 8;
    private const uint JitterSequence = 16;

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
    private readonly FogMedium _medium;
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
    private bool _recorded;
    private int _writeIndex;
    private uint _jitterIndex;

    internal FroxelFogFeature(PbrContext ctx)
    {
        _ctx = ctx;
        _medium = new FogMedium(ctx);
    }

    public FeatureDefinition Definition => PbrFeatures.Fog;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>The local volumes this frame's grid samples.</summary>
    public int VolumeCount => _medium.VolumeCount;

    /// <summary>Whether this frame's froxels blended in the previous frame's, reprojected.</summary>
    public bool HistoryReady { get; private set; }

    public void Resize(uint width, uint height)
    {
        if (_applyPipeline.IsValid) _ctx.Targets.Ensure(PbrTargets.FogColor, _ctx.RenderSizeTarget(PbrTargets.HdrFormat));
    }

    public void OnEnabledChanged(bool enabled)
    {
        _medium.Reset();
        HistoryReady = false;
        _historyValid = false;
        if (!enabled) ReleaseTargets();
    }

    public void PrepareFrame() => _medium.Prepare(PbrFogIntegration.Froxels);

    public void Setup(in FrameContext frame)
    {
        HistoryReady = false;
        _recorded = false;
        if (!_medium.TryBegin(frame, PbrFogIntegration.Froxels, out var inputs))
        {
            if (!_ctx.Scene.Fog.Enabled || _ctx.Scene.Fog.Integration != PbrFogIntegration.Froxels) ReleaseTargets();
            return;
        }
        EnsureResources();
        var uniforms = _medium.Uniforms(inputs);
        Prepare(inputs.Settings, ref uniforms);
        _medium.Upload(uniforms);
        var output = frame.Graph.Texture(PbrTargets.FogColor);
        AddPasses(frame.Graph, inputs, output);
        frame.Blackboard.Advance(PbrResults.SceneColor, inputs.Source, output);
    }

    private void Prepare(PbrFog settings, ref FogUniformsGpu uniforms)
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
        var recreated = EnsureTargets(grid);
        HistoryReady = blend > 0f && _historyValid && !recreated && _current.SameGrid(_history);

        var jitter = blend > 0f ? Jitter(_jitterIndex) : new Vector3(0.5f);
        uniforms.Froxels = new Vector4(grid.Width, grid.Height, grid.Depth, HistoryReady ? blend : 0f);
        uniforms.Jitter = new Vector4(jitter, 0f);
        uniforms.Screen = new Vector4(_ctx.RenderSize.Width, _ctx.RenderSize.Height, _history.Perspective ? 1f : 0f, 0f);
        uniforms.CameraPos = new Vector4(_current.Eye, 0f);
        uniforms.PreviousCameraPos = new Vector4(_history.Eye, 0f);
        uniforms.InvViewProj = _current.InverseViewProjection;
        uniforms.PreviousViewProj = _history.ViewProjection;
        uniforms.PreviousInvViewProj = _history.InverseViewProjection;
    }

    /// <summary>Where in its cell every froxel samples this frame.</summary>
    /// <remarks>Each axis visits the centres of all sixteen strata of the cell, in its own order, so
    /// the blended history averages the whole cell rather than leaning toward one corner.</remarks>
    internal static Vector3 Jitter(uint index)
    {
        var sample = index % JitterSequence;
        return new Vector3(Stratum((uint)(AntiAliasingMath.Halton(sample, 2) * JitterSequence)),
            Stratum(sample * 7 + 3), Stratum(sample * 11 + 9));
    }

    private static float Stratum(uint slot) => (slot % JitterSequence + 0.5f) / JitterSequence;

    private void AddPasses(FrameGraph graph, in FogInputs inputs, GraphTexture output)
    {
        var history = graph.Texture(PbrTargets.FogScattering[1 - _writeIndex]);
        var scattering = graph.Texture(PbrTargets.FogScattering[_writeIndex]);
        var integrated = graph.Texture(PbrTargets.FogIntegrated);
        graph.AddComputePass("Fog.Froxels.Scatter", RenderPassEvent.AfterTransparent, 48)
            // Its grid is also the next frame's history.
            .NeverCull()
            .BindGroup(0, "PbrFogScatter", _scatterLayout!,
            [
                GraphBinding.Texture(0, history),
                GraphBinding.Sampler(1, _ctx.LinearClampSampler),
                GraphBinding.StorageTexture(2, scattering),
                _medium.UniformBinding(3),
                _medium.VolumeBinding(4),
            ])
            .BindGroup(1, "PbrFogScatterLighting", _scatterLightingLayout!, _medium.LightingBindings(inputs))
            .Record(this, RecordScatter);
        graph.AddComputePass("Fog.Froxels.Accumulate", RenderPassEvent.AfterTransparent, 49)
            .BindGroup(0, "PbrFogAccumulate", _accumulateLayout!,
            [
                GraphBinding.Texture(0, scattering),
                GraphBinding.StorageTexture(2, integrated),
                _medium.UniformBinding(3),
            ])
            .Record(this, RecordAccumulate);
        graph.AddRasterPass("Fog.Froxels.Apply", RenderPassEvent.AfterTransparent, 50)
            .Color(0, output, LoadOp.Clear, clear: new ColorRgba(0, 0, 0, 0))
            .BindGroup(0, "PbrFogApply", _applyLayout!,
            [
                GraphBinding.Texture(0, inputs.Source),
                GraphBinding.Sampler(1, _ctx.LinearClampSampler),
                GraphBinding.Texture(2, graph.Texture(PbrTargets.Depth)),
                _medium.UniformBinding(3),
                GraphBinding.Texture(4, integrated),
            ])
            .Record(this, RecordApply);
    }

    void IEngineProgramUser.WarmUp() => EnsureResources();

    private void EnsureResources()
    {
        if (_applyPipeline.IsValid) return;
        var scatter = FogMedium.Load(_ctx.Shaders, ScatterProgram, volumes: true);
        var accumulate = FogMedium.Load(_ctx.Shaders, AccumulateProgram, volumes: false);
        var apply = FogMedium.Load(_ctx.Shaders, ApplyProgram, volumes: false);
        _scatterLayout = ShaderPrograms.FindGroup(scatter, 0);
        _scatterLightingLayout = ShaderPrograms.FindGroup(scatter, 1);
        _accumulateLayout = ShaderPrograms.FindGroup(accumulate, 0);
        _applyLayout = ShaderPrograms.FindGroup(apply, 0);
        _scatterPipeline = _ctx.Renderer.CreateComputePipeline(scatter);
        _accumulatePipeline = _ctx.Renderer.CreateComputePipeline(accumulate);
        _applyPipeline = _ctx.Renderer.CreatePipeline(apply, PbrTargets.HdrFormat);
    }

    /// <summary>Declares the grids; true when a scattering grid was (re)created, holding no history.</summary>
    private bool EnsureTargets(PbrFroxelGrid grid)
    {
        var desc = new TextureDesc(null, (uint)grid.Width, (uint)grid.Height, (uint)grid.Depth, 1, 1,
            TextureDimension.D3, PbrTargets.HdrFormat, TextureUsage.TextureBinding | TextureUsage.StorageBinding);
        var recreated = false;
        foreach (var name in PbrTargets.FogScattering) recreated |= _ctx.Targets.Ensure(name, desc);
        _ctx.Targets.Ensure(PbrTargets.FogIntegrated, desc);
        return recreated;
    }

    /// <summary>Frees the grids, and the history in them, at once rather than at the frame's end: a
    /// dropped frame still freed them.</summary>
    private void ReleaseTargets()
    {
        _historyValid = false;
        foreach (var name in PbrTargets.FogScattering) _ctx.Targets.Release(name);
        _ctx.Targets.Release(PbrTargets.FogIntegrated);
    }

    private static uint Workgroups(int cells) => ((uint)cells + Workgroup - 1) / Workgroup;

    private static void RecordScatter(FroxelFogFeature self, ref PassRecording pass, int _)
    {
        var grid = self._current.Grid;
        pass.Encoder.SetComputePipeline(self._scatterPipeline);
        pass.SetBindGroup(0);
        pass.SetBindGroup(1);
        pass.Encoder.Dispatch(new DispatchCommand(Workgroups(grid.Width), Workgroups(grid.Height), (uint)grid.Depth));
        self._recorded = true;
    }

    private static void RecordAccumulate(FroxelFogFeature self, ref PassRecording pass, int _)
    {
        var grid = self._current.Grid;
        pass.Encoder.SetComputePipeline(self._accumulatePipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand(Workgroups(grid.Width), Workgroups(grid.Height), 1));
    }

    private static void RecordApply(FroxelFogFeature self, ref PassRecording pass, int _) =>
        Fullscreen.Record(ref pass, self._applyPipeline);

    /// <summary>The grid this frame wrote becomes the next frame's history only if the GPU ran it.</summary>
    public void EndFrame(bool submitted)
    {
        if (!submitted) return;
        if (!_recorded)
        {
            _historyValid = false;
            return;
        }
        _history = _current;
        _historyValid = true;
        _writeIndex = 1 - _writeIndex;
        _jitterIndex++;
    }

    private const string ScatterProgram = "Shaders.fogScatter";
    private const string AccumulateProgram = "Shaders.fogAccumulate";
    private const string ApplyProgram = "Shaders.fogApply";

    /// <summary>Destroys the pipelines, which the next frame that draws fog builds from the programs as they are then.</summary>
    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name is ScatterProgram or AccumulateProgram or ApplyProgram) DestroyPipelines();
    }

    private void DestroyPipelines()
    {
        if (!_applyPipeline.IsValid) return;
        _ctx.Renderer.DestroyComputePipeline(_scatterPipeline);
        _ctx.Renderer.DestroyComputePipeline(_accumulatePipeline);
        _ctx.Renderer.DestroyPipeline(_applyPipeline);
        _scatterPipeline = default;
        _accumulatePipeline = default;
        _applyPipeline = default;
    }

    public void Dispose()
    {
        DestroyPipelines();
        _medium.Dispose();
    }
}
