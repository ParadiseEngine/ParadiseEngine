using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Gathers the jittered samples of several frames at the output size.</summary>
/// <remarks>Built from temporal antialiasing (taa.slang): the same motion, depth rejection and variance bounds, over a history that
/// has the output's size and no jitter. See RENDER_SCALE.md.</remarks>
internal sealed class TemporalUpscaler(PbrContext ctx) : IUpscaler
{
    private const string PrepareProgram = "Shaders.upscalePrepare";
    private const string ResolveProgram = "Shaders.upscale";
    // The same two for a frame in which a material says something of its past: every other frame runs the programs without.
    private const string PrepareHistoryProgram = "Shaders.upscalePrepareHistory";
    private const string ResolveHistoryProgram = "Shaders.upscaleHistory";
    private const string Motion = "PbrUpscaleMotion";
    private static readonly string[] s_color = ["PbrUpscaleColor0", "PbrUpscaleColor1"];
    private static readonly string[] s_surface = ["PbrUpscaleSurface0", "PbrUpscaleSurface1"];

    private ComputePipelineHandle _prepare;
    private ComputePipelineHandle _resolve;
    private BindGroupLayoutDesc _prepareLayout = null!;
    private BindGroupLayoutDesc _resolveLayout = null!;
    private ComputePipelineHandle _prepareHistory;
    private ComputePipelineHandle _resolveHistory;
    private BindGroupLayoutDesc _prepareHistoryLayout = null!;
    private BindGroupLayoutDesc _resolveHistoryLayout = null!;
    private bool _surfaces;
    private BufferHandle _prepareUniforms;
    private BufferHandle _resolveUniforms;
    private int _writeIndex;
    private FrameSize _render;
    private FrameSize _output;
    private Matrix4x4 _previousInverseProjection;
    private Matrix4x4 _previousViewProjection;
    private Matrix4x4 _previousSkyProjection;

    public GraphTexture AddPasses(in FrameContext frame, in UpscalingInputs inputs)
    {
        WarmUp();
        _surfaces = inputs.Surfaces is not null;
        if (_surfaces) EnsureHistoryPipelines();
        (_render, _output) = (inputs.RenderSize, inputs.OutputSize);
        const TextureUsage Usage = TextureUsage.TextureBinding | TextureUsage.StorageBinding;
        ctx.Targets.Ensure(Motion, ctx.RenderSizeTarget(TextureFormat.Rgba16Float) with { Usage = Usage });
        for (var i = 0; i < 2; i++)
        {
            ctx.Targets.Ensure(s_color[i], ctx.OutputSizeTarget(TextureFormat.Rgba16Float) with { Usage = Usage });
            ctx.Targets.Ensure(s_surface[i], ctx.RenderSizeTarget(TextureFormat.Rgba16Float) with { Usage = Usage });
        }
        UploadUniforms(inputs);

        var graph = frame.Graph;
        var motion = graph.Texture(Motion);
        var output = graph.Texture(s_color[_writeIndex]);
        graph.AddComputePass("Upscaling.Prepare", RenderPassEvent.BeforePost, 5)
            // Its surfaces are the next frame's history, and the color below is too, whether or not anything shows it.
            .NeverCull()
            .BindGroup(0, "PbrUpscalePrepare", _surfaces ? _prepareHistoryLayout : _prepareLayout, With(inputs.Surfaces, 10, previous: true,
            [
                GraphBinding.Buffer(0, _prepareUniforms, 0, (ulong)Unsafe.SizeOf<UpscalePrepareUniformsGpu>()),
                GraphBinding.Texture(1, inputs.Motion),
                GraphBinding.Texture(2, inputs.MotionDepth),
                GraphBinding.Texture(3, inputs.Depth),
                GraphBinding.Texture(4, inputs.Color),
                GraphBinding.Texture(5, graph.Texture(s_surface[1 - _writeIndex])),
                GraphBinding.Sampler(6, ctx.LinearClampSampler),
                GraphBinding.StorageTexture(7, motion),
                GraphBinding.StorageTexture(8, graph.Texture(s_surface[_writeIndex])),
                GraphBinding.Texture(9, graph.Texture(s_color[1 - _writeIndex])),
            ]))
            .Record(this, static (TemporalUpscaler self, ref PassRecording pass, int _) =>
                Dispatch(ref pass, self._surfaces ? self._prepareHistory : self._prepare, self._render));
        graph.AddComputePass("Upscaling.Resolve", RenderPassEvent.BeforePost, 5)
            .NeverCull()
            .BindGroup(0, "PbrUpscaleResolve", _surfaces ? _resolveHistoryLayout : _resolveLayout, With(inputs.Surfaces, 6, previous: false,
            [
                GraphBinding.Buffer(0, _resolveUniforms, 0, (ulong)Unsafe.SizeOf<UpscaleUniformsGpu>()),
                GraphBinding.Texture(1, inputs.Color),
                GraphBinding.Texture(2, motion),
                GraphBinding.Texture(3, graph.Texture(s_color[1 - _writeIndex])),
                GraphBinding.Sampler(4, ctx.LinearClampSampler),
                GraphBinding.StorageTexture(5, output),
            ]))
            .Record(this, static (TemporalUpscaler self, ref PassRecording pass, int _) =>
                Dispatch(ref pass, self._surfaces ? self._resolveHistory : self._resolve, self._output));
        return output;
    }

    private readonly GraphBinding[] _bindings = new GraphBinding[12];

    /// <summary>A pass's bindings and, where there is one, the surface history's from <paramref name="binding"/> on.</summary>
    private ReadOnlySpan<GraphBinding> With(SurfaceHistoryFrameData? surfaces, uint binding, bool previous, ReadOnlySpan<GraphBinding> bindings)
    {
        bindings.CopyTo(_bindings);
        var count = bindings.Length;
        if (surfaces is { } history)
        {
            _bindings[count++] = GraphBinding.Texture(binding, history.Current);
            if (previous) _bindings[count++] = GraphBinding.Texture(binding + 1, history.Previous);
        }
        return _bindings.AsSpan(0, count);
    }

    private void EnsureHistoryPipelines()
    {
        if (_resolveHistory.IsValid) return;
        var prepare = ctx.Shaders.Load(PrepareHistoryProgram);
        var resolve = ctx.Shaders.Load(ResolveHistoryProgram);
        ShaderStruct.VerifyUniform<UpscalePrepareUniformsGpu>(prepare, "prepare");
        ShaderStruct.VerifyUniform<UpscaleUniformsGpu>(resolve, "upscale");
        _prepareHistoryLayout = ShaderPrograms.FindGroup(prepare, 0);
        _resolveHistoryLayout = ShaderPrograms.FindGroup(resolve, 0);
        _prepareHistory = ctx.Renderer.CreateComputePipeline(prepare);
        _resolveHistory = ctx.Renderer.CreateComputePipeline(resolve);
    }

    private static void Dispatch(ref PassRecording pass, ComputePipelineHandle pipeline, FrameSize size)
    {
        pass.Encoder.SetComputePipeline(pipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand((size.Width + 7) / 8, (size.Height + 7) / 8, 1));
    }

    private Matrix4x4 SkyProjection()
    {
        var rotation = ctx.View;
        rotation.Translation = Vector3.Zero;
        return PbrMath.ViewProjection(rotation, ctx.DeviceProjection);
    }

    private Matrix4x4 InverseProjection() => Matrix4x4.Invert(ctx.DeviceProjection, out var inverse) ? inverse : Matrix4x4.Identity;

    private static Matrix4x4 ToPrevious(in Matrix4x4 current, in Matrix4x4 previous) =>
        Matrix4x4.Invert(current, out var inverse) ? inverse * previous : Matrix4x4.Identity;

    private void UploadUniforms(in UpscalingInputs inputs)
    {
        var settings = ctx.Scene.Taa;
        var prepare = new UpscalePrepareUniformsGpu
        {
            Screen = inputs.RenderSize.TexelAndPixels,
            Parameters = new Vector4(ctx.MotionJitterDelta,
                AntiAliasingMath.FiniteClamp(settings.DepthThreshold, 0.0001f, 0.2f, 0.02f), inputs.HistoryValid ? 1f : 0f),
            InverseProjection = InverseProjection(),
            PreviousInverseProjection = _previousInverseProjection,
            JitterUv = ctx.ProjectionJitterUv,
            OutputPixels = new Vector2(inputs.OutputSize.Width, inputs.OutputSize.Height),
            WorldToPrevious = ToPrevious(ctx.ViewProjection, _previousViewProjection),
            SkyToPrevious = ToPrevious(SkyProjection(), _previousSkyProjection),
        };
        ctx.Renderer.UpdateBuffer<UpscalePrepareUniformsGpu>(_prepareUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref prepare, 1));
        var weight = AntiAliasingMath.FiniteClamp(settings.HistoryWeight, 0f, 0.98f, 0.9f);
        var resolve = new UpscaleUniformsGpu
        {
            Render = inputs.RenderSize.TexelAndPixels,
            Output = inputs.OutputSize.TexelAndPixels,
            Jitter = inputs.JitterPixels,
            MostSamples = weight / (1f - weight),
            VarianceGamma = AntiAliasingMath.FiniteClamp(settings.VarianceGamma, 0.5f, 3f, 1.25f),
            HistoryValid = inputs.HistoryValid ? 1f : 0f,
        };
        ctx.Renderer.UpdateBuffer<UpscaleUniformsGpu>(_resolveUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref resolve, 1));
    }

    public void FrameSubmitted()
    {
        _previousInverseProjection = InverseProjection();
        _previousViewProjection = ctx.ViewProjection;
        _previousSkyProjection = SkyProjection();
        _writeIndex = 1 - _writeIndex;
    }

    public void WarmUp()
    {
        if (_resolve.IsValid) return;
        var prepare = ctx.Shaders.Load(PrepareProgram);
        var resolve = ctx.Shaders.Load(ResolveProgram);
        ShaderStruct.VerifyUniform<UpscalePrepareUniformsGpu>(prepare, "prepare");
        ShaderStruct.VerifyUniform<UpscaleUniformsGpu>(resolve, "upscale");
        _prepareLayout = ShaderPrograms.FindGroup(prepare, 0);
        _resolveLayout = ShaderPrograms.FindGroup(resolve, 0);
        _prepareUniforms = ctx.Renderer.CreateBuffer(new BufferDesc("PbrUpscalePrepareUniforms",
            (ulong)Unsafe.SizeOf<UpscalePrepareUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        _resolveUniforms = ctx.Renderer.CreateBuffer(new BufferDesc("PbrUpscaleUniforms",
            (ulong)Unsafe.SizeOf<UpscaleUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        _prepare = ctx.Renderer.CreateComputePipeline(prepare);
        _resolve = ctx.Renderer.CreateComputePipeline(resolve);
    }

    public void ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (!_resolve.IsValid) return;
        if (name == PrepareProgram) EnginePrograms.Swap(ctx.Renderer, ref _prepare, ctx.Renderer.CreateComputePipeline(program));
        else if (name == ResolveProgram) EnginePrograms.Swap(ctx.Renderer, ref _resolve, ctx.Renderer.CreateComputePipeline(program));
        if (!_resolveHistory.IsValid) return;
        if (name == PrepareHistoryProgram) EnginePrograms.Swap(ctx.Renderer, ref _prepareHistory, ctx.Renderer.CreateComputePipeline(program));
        else if (name == ResolveHistoryProgram) EnginePrograms.Swap(ctx.Renderer, ref _resolveHistory, ctx.Renderer.CreateComputePipeline(program));
    }

    public void Release()
    {
        ctx.Targets.Release(Motion);
        foreach (var name in s_color) ctx.Targets.Release(name);
        foreach (var name in s_surface) ctx.Targets.Release(name);
    }

    public void Dispose()
    {
        Release();
        if (!_resolve.IsValid) return;
        ctx.Renderer.DestroyComputePipeline(_prepare);
        ctx.Renderer.DestroyComputePipeline(_resolve);
        ctx.Renderer.DestroyBuffer(_prepareUniforms);
        ctx.Renderer.DestroyBuffer(_resolveUniforms);
        if (!_resolveHistory.IsValid) return;
        ctx.Renderer.DestroyComputePipeline(_prepareHistory);
        ctx.Renderer.DestroyComputePipeline(_resolveHistory);
    }
}
