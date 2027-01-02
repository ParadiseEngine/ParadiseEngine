using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Accumulates jittered HDR color using camera, rigid and skinned motion vectors.</summary>
public sealed class TemporalAntiAliasingFeature : IRenderFeature, IEngineProgramUser
{
    private static readonly string[] s_historyColor = ["PbrTaaColor0", "PbrTaaColor1"];
    private static readonly string[] s_historyDepth = ["PbrTaaDepth0", "PbrTaaDepth1"];
    private readonly PbrContext _ctx;
    private readonly RenderPipeline _features;
    private ShaderProgramDesc? _program;
    private ComputePipelineHandle _resolvePipeline;
    private BufferHandle _uniformBuffer;
    private BindGroupLayoutDesc _layout = null!;
    // The resolve of a frame in which a material says something of its past (SurfaceHistoryFrameData).
    private ComputePipelineHandle _historyPipeline;
    private BindGroupLayoutDesc _historyLayout = null!;
    private bool _surfaces;
    private BufferHandle _historyUniforms;
    private readonly GraphBinding[] _bindings = new GraphBinding[12];
    private PbrScene? _scene;
    private TaaSettings? _settings;
    private ulong _version;
    private uint _sample;
    private int _writeIndex;
    private bool _historyValid;
    private bool _active;
    private bool _recorded;
    private Matrix4x4 _previousInverseProjection;

    internal TemporalAntiAliasingFeature(PbrContext ctx, RenderPipeline features)
    {
        _ctx = ctx;
        _features = features;
    }

    public FeatureDefinition Definition => PbrFeatures.TemporalAntiAliasing;
    public FrameRequirements Requires => _active ? FrameRequirements.MotionVectors : FrameRequirements.None;

    /// <summary>Whether the current resolve could read a preceding rendered frame.</summary>
    public bool HistoryReady { get; private set; }
    /// <summary>The current frame's camera offset in pixels of the render size, from the top left.</summary>
    public Vector2 JitterPixels { get; private set; }

    /// <summary>Discards accumulated color and restarts sampling on the next frame.</summary>
    public void ResetHistory()
    {
        _historyValid = false;
        HistoryReady = false;
        _sample = 0;
        JitterPixels = Vector2.Zero;
    }

    public void Resize(uint width, uint height) => ResetHistory();

    public void OnEnabledChanged(bool enabled)
    {
        ResetHistory();
        _active = false;
    }

    public void PrepareFrame()
    {
        var scene = _ctx.Scene;
        _active = scene.Taa.Enabled && !_ctx.TemporalUpscaling && _features.IsEnabled(PbrFeatures.MotionVectors.Id)
            && _features.IsEnabled(PbrFeatures.Scene.Id);
        if (!_active)
        {
            ResetHistory();
            return;
        }
        var settings = TaaSettings.Of(scene.Taa);
        if (!ReferenceEquals(_scene, scene) || _version != scene.TemporalHistoryVersion || _settings != settings)
            ResetHistory();
        _scene = scene;
        _version = scene.TemporalHistoryVersion;
        _settings = settings;
        var scale = AntiAliasingMath.FiniteClamp(scene.Taa.JitterScale, 0f, 2f, 1f);
        JitterPixels = AntiAliasingMath.Jitter(_sample) * scale;
        _ctx.TemporalSample = _sample + 1;
        _ctx.SetProjection(AntiAliasingMath.JitterProjection(_ctx.Projection, JitterPixels, _ctx.RenderSize.Width, _ctx.RenderSize.Height),
            JitterPixels / new Vector2(_ctx.RenderSize.Width, _ctx.RenderSize.Height));
    }

    public void Setup(in FrameContext frame)
    {
        _recorded = false;
        if (!_active || !frame.Blackboard.TryGet(PbrResults.SceneColor, out var source)
            || !frame.Blackboard.TryGet(PbrResults.MotionVectors, out var motion))
        {
            ResetHistory();
            if (_ctx.TemporalUpscaling) ReleaseTargets();
            return;
        }
        EnsureResources();
        for (var i = 0; i < 2; i++)
        {
            var usage = TextureUsage.TextureBinding | TextureUsage.StorageBinding;
            _ctx.Targets.Ensure(s_historyColor[i], _ctx.RenderSizeTarget(TextureFormat.Rgba16Float) with { Usage = usage });
            _ctx.Targets.Ensure(s_historyDepth[i], _ctx.RenderSizeTarget(TextureFormat.R32Float) with { Usage = usage });
        }
        var settings = _ctx.Scene.Taa;
        HistoryReady = _historyValid;
        var uniforms = new TemporalUniformsGpu
        {
            Screen = _ctx.RenderSize.TexelAndPixels,
            Parameters = new Vector4(
                AntiAliasingMath.FiniteClamp(settings.HistoryWeight, 0f, 0.98f, 0.9f),
                AntiAliasingMath.FiniteClamp(settings.VarianceGamma, 0.5f, 3f, 1.25f),
                AntiAliasingMath.FiniteClamp(settings.DepthThreshold, 0.0001f, 0.2f, 0.02f), HistoryReady ? 1f : 0f),
            PreviousInverseProjection = _previousInverseProjection,
        };
        _ctx.Renderer.UpdateBuffer<TemporalUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        var graph = frame.Graph;
        _surfaces = frame.Blackboard.TryGet(SurfaceHistoryFrameData.Key, out var surfaces);
        if (_surfaces) EnsureHistoryPipeline();
        var output = graph.Texture(s_historyColor[_writeIndex]);
        var outputDepth = graph.Texture(s_historyDepth[_writeIndex]);
        graph.AddComputePass("Taa.Resolve", RenderPassEvent.BeforePost)
            // Both outputs are next frame's history, including when Composite is switched off.
            .NeverCull()
            .BindGroup(0, "PbrTaaResolve", _surfaces ? _historyLayout : _layout, With(graph, surfaces,
            [
                GraphBinding.Buffer(0, _uniformBuffer, 0, (ulong)Unsafe.SizeOf<TemporalUniformsGpu>()),
                GraphBinding.Texture(1, source),
                GraphBinding.Texture(2, motion),
                GraphBinding.Texture(3, graph.Texture(PbrTargets.Depth)),
                GraphBinding.Texture(4, graph.Texture(s_historyColor[1 - _writeIndex])),
                GraphBinding.Texture(5, graph.Texture(s_historyDepth[1 - _writeIndex])),
                GraphBinding.StorageTexture(6, output),
                GraphBinding.StorageTexture(7, outputDepth),
            ]))
            .Record(this, Record);
        frame.Blackboard.Advance(PbrResults.SceneColor, source, output);
    }

    private ReadOnlySpan<GraphBinding> With(FrameGraph graph, in SurfaceHistoryFrameData surfaces, ReadOnlySpan<GraphBinding> bindings)
    {
        bindings.CopyTo(_bindings);
        if (!_surfaces) return _bindings.AsSpan(0, bindings.Length);
        _bindings[8] = GraphBinding.Texture(8, surfaces.Current);
        _bindings[9] = GraphBinding.Texture(9, surfaces.Previous);
        _bindings[10] = GraphBinding.Texture(10, graph.Texture(PbrTargets.MotionDepth));
        var uniforms = new TemporalHistoryUniformsGpu { Jitter = JitterPixels };
        _ctx.Renderer.UpdateBuffer<TemporalHistoryUniformsGpu>(_historyUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        _bindings[11] = GraphBinding.Buffer(11, _historyUniforms, 0, (ulong)Unsafe.SizeOf<TemporalHistoryUniformsGpu>());
        return _bindings;
    }

    private void EnsureHistoryPipeline()
    {
        if (_historyPipeline.IsValid) return;
        var program = _ctx.Shaders.Load(HistoryProgram);
        ShaderStruct.VerifyUniform<TemporalUniformsGpu>(program, "temporal");
        ShaderStruct.VerifyUniform<TemporalHistoryUniformsGpu>(program, "temporalHistory");
        _historyLayout = ShaderPrograms.FindGroup(program, 0);
        _historyUniforms = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrTaaHistoryUniforms",
            (ulong)Unsafe.SizeOf<TemporalHistoryUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        _historyPipeline = _ctx.Renderer.CreateComputePipeline(program);
    }

    void IEngineProgramUser.WarmUp() => EnsureResources();

    private void EnsureResources()
    {
        if (_program is not null) return;
        _program = _ctx.Shaders.Load(Program);
        ShaderStruct.VerifyUniform<TemporalUniformsGpu>(_program, "temporal");
        _layout = ShaderPrograms.FindGroup(_program, 0);
        _resolvePipeline = _ctx.Renderer.CreateComputePipeline(_program);
        _uniformBuffer = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrTaaUniforms",
            (ulong)Unsafe.SizeOf<TemporalUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
    }

    private void ReleaseTargets()
    {
        for (var i = 0; i < 2; i++)
        {
            _ctx.Targets.Release(s_historyColor[i]);
            _ctx.Targets.Release(s_historyDepth[i]);
        }
    }

    private static void Record(TemporalAntiAliasingFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._surfaces ? self._historyPipeline : self._resolvePipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand((self._ctx.RenderSize.Width + 7) / 8, (self._ctx.RenderSize.Height + 7) / 8, 1));
        self._recorded = true;
    }

    /// <summary>The resolve wrote the history and used this sample only if the frame was submitted.</summary>
    public void EndFrame(bool submitted)
    {
        if (!_recorded || !submitted) return;
        _previousInverseProjection = Matrix4x4.Invert(_ctx.DeviceProjection, out var inverse) ? inverse : Matrix4x4.Identity;
        _historyValid = true;
        _sample = (_sample + 1) % AntiAliasingMath.SampleCount;
        _writeIndex = 1 - _writeIndex;
    }

    private const string Program = "Shaders.taa";
    private const string HistoryProgram = "Shaders.taaHistory";

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name == HistoryProgram && _historyPipeline.IsValid)
            EnginePrograms.Swap(_ctx.Renderer, ref _historyPipeline, _ctx.Renderer.CreateComputePipeline(program));
        if (name != Program || _program is null) return;
        EnginePrograms.Swap(_ctx.Renderer, ref _resolvePipeline, _ctx.Renderer.CreateComputePipeline(program));
        _program = program;
    }

    public void Dispose()
    {
        if (_program is null) return;
        _ctx.Renderer.DestroyComputePipeline(_resolvePipeline);
        if (_historyPipeline.IsValid)
        {
            _ctx.Renderer.DestroyComputePipeline(_historyPipeline);
            _ctx.Renderer.DestroyBuffer(_historyUniforms);
        }
        _ctx.Renderer.DestroyBuffer(_uniformBuffer);
    }
}
