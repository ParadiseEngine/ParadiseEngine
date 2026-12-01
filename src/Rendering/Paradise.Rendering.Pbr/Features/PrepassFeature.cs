using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Produces opaque depth, world normals and SSAO uniforms for the scene.</summary>
/// <remarks>Publish prepass targets when SSAO or DepthNormalPrepass is required; otherwise bind
/// black and let the graph cull the pass. Set SSAO intensity to zero whenever SSAO is
/// off.</remarks>
public sealed class PrepassFeature : IRenderFeature
{
    private readonly PbrContext _ctx;
    private VisibilityFrameData _visibility;
    private readonly DepthBatching _batches = new();
    private readonly DepthInstanceBuffer<DrawUniformsGpu> _instances;
    private ShaderProgramDesc? _instancedProgram;
    // Indexed by PipelineVariants.Index(skinned, facing): the prepass culls and winds as the main pass
    // does, so its depth and normals describe the surfaces the scene actually shows.
    private readonly PipelineHandle[] _instancedPipelines = new PipelineHandle[PipelineVariants.Count];
    // Alpha-tested twins of both tables, for cutout materials: they bind the material in group 2.
    private ShaderProgramDesc? _cutoutProgram;
    private ShaderProgramDesc? _cutoutInstancedProgram;
    private readonly PipelineHandle[] _cutoutPipelines = new PipelineHandle[PipelineVariants.Count];
    private readonly PipelineHandle[] _cutoutInstancedPipelines = new PipelineHandle[PipelineVariants.Count];
    private ShaderProgramDesc? _gpuProgram;
    // Indexed by PipelineVariants.FacingIndex: GPU-driven groups are rigid and never cut out.
    private readonly PipelineHandle[] _gpuPipelines = new PipelineHandle[PipelineVariants.Facings];
    private GpuDrivenFrameData _gpu;
    private FrameBlackboard? _frameBlackboard;
    private SsaoUniformsGpu _uniforms;
    private readonly ShaderProgramDesc _program;
    private readonly PipelineHandle[] _pipelines = new PipelineHandle[PipelineVariants.Count];
    private readonly JointBinding _jointGroup;

    internal PrepassFeature(PbrContext ctx)
    {
        _ctx = ctx;
        var renderer = ctx.Renderer;
        _instances = new DepthInstanceBuffer<DrawUniformsGpu>(renderer, "PbrPrepassInstances");

        // Reuses the main draw ring/group (its group 0 is the same DrawUniforms, made
        // dynamic-offset). Reflection declares the full stream while this pass reads position and normal.
        _program = ShaderPrograms.WithDynamicDrawRing(ShaderPrograms.Load("Shaders.depthNormalPrepass"));
        UniformLayoutValidator.ValidateDraw(_program);
        var ssao = default(SsaoUniformsGpu);
        ShaderMirror.Uniform(ctx.Programs.BuiltIn, "ssao", ref ssao)
            .Field("params", ref ssao.Params)
            .Field("screen", ref ssao.Screen)
            .Field("rtao", ref ssao.Rtao)
            .End();
        _pipelines[PipelineVariants.Index(skinned: false, default)] = CreateVariant(_program, skinned: false, default);
        _jointGroup = new JointBinding(ctx, "PbrPrepassJointGroup", ShaderPrograms.FindGroup(_program, 1));
        SsaoUniformBuffer = renderer.CreateBuffer(new BufferDesc(
            "PbrSsaoUniforms", (ulong)Unsafe.SizeOf<SsaoUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));

        EnsureTargets();
    }

    public const TextureFormat NormalFormat = TextureFormat.Rgba16Float;

    public FeatureDefinition Definition => PbrFeatures.Prepass;
    public FrameRequirements Requires => FrameRequirements.None;

    public int DrawCalls { get; private set; }
    public int SavedDrawCalls { get; private set; }

    /// <summary>Group-3 SSAO uniforms: intensity, radius, bias, power, and the screen size.</summary>
    internal BufferHandle SsaoUniformBuffer { get; }

    public void Resize(uint width, uint height) => EnsureTargets();

    /// <summary>Clears retained draw statistics and SSAO parameters when disabled.</summary>
    /// <remarks>Scene consumers use neutral resources when no PrepassFrameData is published.</remarks>
    public void OnEnabledChanged(bool enabled)
    {
        DrawCalls = SavedDrawCalls = 0;
        if (!enabled) UploadSsaoUniforms(new SsaoUniformsGpu { Screen = ScreenParams() });
    }

    private Vector4 ScreenParams() => new(1f / _ctx.Width, 1f / _ctx.Height, _ctx.Width, _ctx.Height);

    private void UploadSsaoUniforms(in SsaoUniformsGpu uniforms) =>
        _ctx.Renderer.UpdateBuffer<SsaoUniformsGpu>(
            SsaoUniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in uniforms), 1));

    private void EnsureTargets()
    {
        _ctx.Targets.Ensure(PbrTargets.PrepassNormal, _ctx.FrameTarget(NormalFormat));
        _ctx.Targets.Ensure(PbrTargets.PrepassDepth, _ctx.FrameTarget(TextureFormat.Depth32Float));
    }

    public void Setup(in FrameContext frame)
    {
        _visibility = frame.Blackboard.GetOrDefault(VisibilityFrameData.Key, default);
        _gpu = frame.Blackboard.GetOrDefault(GpuDrivenFrameData.Key, default);
        frame.Blackboard.Publish(PrepassFrameData.Key, new PrepassFrameData(SsaoUniformBuffer));
        DrawCalls = SavedDrawCalls = 0;
        _instances.Count = 0;
        var scene = _ctx.Scene;
        var s = scene.Ssao;
        var hasOpaque = _ctx.Opaque.Count > 0 || _gpu.Active;
        // Intensity 0 (SSAO off, or nothing opaque this frame) makes the shader skip its taps.
        var ssaoRuns = s.Enabled && hasOpaque;
        _frameBlackboard = frame.Blackboard;
        _uniforms = new SsaoUniformsGpu
        {
            Params = new Vector4(ssaoRuns ? s.Intensity : 0f, MathF.Max(s.Radius, 1e-3f), s.Bias, MathF.Max(s.Power, 1e-3f)),
            Screen = ScreenParams(),
            Rtao = new Vector4(0f, 0f, scene.Ssr.MaxRoughness, Math.Clamp(s.Samples, 4, 32)),
        };

        var normal = frame.Graph.Texture(PbrTargets.PrepassNormal);
        var depth = frame.Graph.Texture(PbrTargets.PrepassDepth);
        var prepass = frame.Graph.AddRasterPass("Prepass.DepthNormal", RenderPassEvent.Prepass)
            .Color(0, normal, LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 0f))
            .Depth(depth, LoadOp.Clear, clear: PbrTargets.FarDepth);
        if (_gpu.Active)
        {
            _gpuProgram ??= ShaderPrograms.Load("Shaders.depthNormalPrepassGpu");
            prepass.Reads(_gpu.Arguments)
                .BindGroup(0, "PbrGpuPrepass", ShaderPrograms.FindGroup(_gpuProgram, 0),
                [
                    GraphBinding.TrackedBuffer(0, _gpu.Draws, 0, _gpu.DrawBytes),
                    GraphBinding.TrackedBuffer(1, _gpu.Visible, 0, _gpu.VisibleBytes),
                ]);
        }
        prepass.Record(this, RecordPrepass);

        // Published whenever a consumer wants it; a frame with nothing opaque publishes nothing,
        // so a consumer binds black rather than a cleared target it would misread as geometry.
        var required = (frame.Requirements & FrameRequirements.DepthNormalPrepass) != 0;
        if (hasOpaque && (ssaoRuns || required))
        {
            frame.Blackboard.Publish(PbrResults.PrepassNormal, normal);
            frame.Blackboard.Publish(PbrResults.PrepassDepth, depth);
        }
    }

    public void BeforeSubmit()
    {
        _instances.Upload();
        // These producers set up after the prepass. Only sample textures they actually
        // published this frame, including switch transitions and SSR history warm-up.
        if (_frameBlackboard is null) return;
        _uniforms.Rtao.X = _frameBlackboard.TryGet(PbrResults.RayTracedAo, out _) ? 1f : 0f;
        _uniforms.Rtao.Y = _frameBlackboard.TryGet(PbrResults.SsrReflection, out _) ? 1f : 0f;
        UploadSsaoUniforms(_uniforms);
    }

    // The noninstanced path reuses the main draw slots. Instancing compacts only visible
    // geometry into its own storage order, without changing which equal-depth normal wins.
    private static void RecordPrepass(PrepassFeature self, ref PassRecording pass, int _)
    {
        if (self._ctx.Frame.InstancingEnabled) self.RecordInstanced(ref pass);
        else self.RecordDraws(ref pass);
        self.RecordGpuGroups(ref pass);
    }

    private void RecordDraws(ref PassRecording pass)
    {
        ref var encoder = ref pass.Encoder;
        var ctx = _ctx;
        encoder.SetBindGroup(1, _jointGroup.Group);
        var activePipeline = -1;
        var boundMaterial = -1;
        for (var i = 0; i < ctx.Opaque.Count; i++)
        {
            if (!_visibility.OpaqueVisible(i)) continue;
            var primitive = ctx.Opaque[i].Primitive;
            var variant = PipelineVariants.Index(primitive.Skinned, ctx.Materials.FacingOf(ctx.Opaque[i]));
            var cutout = ctx.Materials.IsCutout(primitive.MaterialId);
            var pipelineKey = cutout ? variant + PipelineVariants.Count : variant;
            if (activePipeline != pipelineKey)
            {
                encoder.SetPipeline(cutout ? CutoutPipeline(variant) : Pipeline(variant));
                activePipeline = pipelineKey;
            }
            if (cutout && boundMaterial != primitive.MaterialId)
            {
                encoder.SetBindGroup(2, ctx.Materials.GetBindGroup(primitive.MaterialId));
                boundMaterial = primitive.MaterialId;
            }
            encoder.SetBindGroup(0, ctx.DrawGroup, dynamicOffset: (uint)(i * ctx.DrawStride));
            encoder.SetVertexBuffer(0, primitive.VertexBuffer, 0, primitive.VertexByteLength);
            encoder.SetIndexBuffer(primitive.IndexBuffer, IndexFormat.Uint32, 0, primitive.IndexByteLength);
            encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
            DrawCalls++;
        }
    }

    private void RecordInstanced(ref PassRecording pass)
    {
        if (_instancedProgram is null)
        {
            _instancedProgram = ShaderPrograms.Load("Shaders.depthNormalPrepassInstanced");
            UniformLayoutValidator.ValidateInstanceDraws(_instancedProgram, "instances");
        }
        _instances.EnsureCapacity(_ctx.Opaque.Count, _instancedProgram);
        _batches.Clear(_ctx.Opaque.Count);
        for (var i = 0; i < _ctx.Opaque.Count; i++)
        {
            if (!_visibility.OpaqueVisible(i)) continue;
            var draw = _ctx.Opaque[i];
            // The main pass already established legal opaque order. Keep that exact order so
            // equal-depth normal winners agree across passes, including custom/masked barriers.
            var materialId = draw.Primitive.MaterialId;
            _batches.Add(i, DepthGeometry.From(draw.Primitive, _ctx.Frame.IsSkinned(draw),
                _ctx.Materials.FacingOf(draw), _ctx.Materials.IsCutout(materialId) ? materialId : -1), reorder: false);
        }
        ref var encoder = ref pass.Encoder;
        encoder.SetBindGroup(1, _jointGroup.Group);
        var activePipeline = -1;
        foreach (var batch in _batches.Batches)
        {
            var geometry = batch.Geometry;
            var variant = PipelineVariants.Index(geometry.SkinnedStream, geometry.Facing);
            var pipelineKey = geometry.IsCutout ? variant + PipelineVariants.Count : variant;
            if (activePipeline != pipelineKey)
            {
                encoder.SetPipeline(geometry.IsCutout ? CutoutInstancedPipeline(variant) : InstancedPipeline(variant));
                activePipeline = pipelineKey;
            }
            if (geometry.IsCutout) encoder.SetBindGroup(2, _ctx.Materials.GetBindGroup(geometry.Cutout));
            var first = _instances.Count;
            for (var index = batch.First; index >= 0; index = _batches.Next(index))
                _instances.Staging[_instances.Count++] = _ctx.Frame.GetUniforms(_ctx.Opaque[index]);
            encoder.SetBindGroup(0, _instances.Group);
            encoder.SetVertexBuffer(0, geometry.VertexBuffer, 0, geometry.VertexByteLength);
            encoder.SetIndexBuffer(geometry.IndexBuffer, IndexFormat.Uint32, 0, geometry.IndexByteLength);
            encoder.DrawIndexed(new DrawIndexedCommand(geometry.IndexCount, (uint)batch.Count, 0, 0, (uint)first));
            DrawCalls++;
            SavedDrawCalls += batch.Count - 1;
        }
    }

    private void RecordGpuGroups(ref PassRecording pass)
    {
        if (!_gpu.Active) return;
        ref var encoder = ref pass.Encoder;
        encoder.SetBindGroup(0, pass.BindGroup(0));
        var activePipeline = default(PipelineHandle);
        foreach (var group in _gpu.Groups.Span)
        {
            ref var pipeline = ref _gpuPipelines[PipelineVariants.FacingIndex(group.Facing)];
            if (!pipeline.IsValid) pipeline = CreateVariant(_gpuProgram!, skinned: false, group.Facing);
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            var primitive = group.Primitive;
            encoder.SetVertexBuffer(0, primitive.VertexBuffer, 0, primitive.VertexByteLength);
            encoder.SetIndexBuffer(primitive.IndexBuffer, IndexFormat.Uint32, 0, primitive.IndexByteLength);
            encoder.DrawIndexedIndirect(_gpu.Command(GpuDrivenFrameData.CameraView, group.Index));
            DrawCalls++;
        }
    }

    private PipelineHandle Pipeline(int variant)
    {
        ref var pipeline = ref _pipelines[variant];
        if (!pipeline.IsValid) pipeline = CreateVariant(_program, PipelineVariants.IsSkinned(variant), PipelineVariants.Facing(variant));
        return pipeline;
    }

    private PipelineHandle InstancedPipeline(int variant)
    {
        ref var pipeline = ref _instancedPipelines[variant];
        if (!pipeline.IsValid) pipeline = CreateVariant(_instancedProgram!, PipelineVariants.IsSkinned(variant), PipelineVariants.Facing(variant));
        return pipeline;
    }

    private PipelineHandle CutoutPipeline(int variant)
    {
        _cutoutProgram ??= ShaderPrograms.WithMaterialGroup(
            ShaderPrograms.WithDynamicDrawRing(ShaderPrograms.Load("Shaders.depthNormalPrepassCutout")), _ctx.Programs.Group(2));
        ref var pipeline = ref _cutoutPipelines[variant];
        if (!pipeline.IsValid) pipeline = CreateVariant(_cutoutProgram, PipelineVariants.IsSkinned(variant), PipelineVariants.Facing(variant));
        return pipeline;
    }

    private PipelineHandle CutoutInstancedPipeline(int variant)
    {
        _cutoutInstancedProgram ??= ShaderPrograms.WithMaterialGroup(
            ShaderPrograms.Load("Shaders.depthNormalPrepassCutoutInstanced"), _ctx.Programs.Group(2));
        ref var pipeline = ref _cutoutInstancedPipelines[variant];
        if (!pipeline.IsValid) pipeline = CreateVariant(_cutoutInstancedProgram, PipelineVariants.IsSkinned(variant), PipelineVariants.Facing(variant));
        return pipeline;
    }

    private PipelineHandle CreateVariant(ShaderProgramDesc program, bool skinned, Facing facing) =>
        _ctx.Renderer.CreatePipeline(
            program, NormalFormat,
            depthStencilFormat: TextureFormat.Depth32Float,
            depthWriteEnabled: true,
            depthCompare: PbrTargets.NearerDepth,
            vertexEntryPoint: skinned ? "vertexMainSkinned" : "vertexMain",
            cullMode: facing.Cull,
            frontFace: facing.FrontFace);

    public void Dispose()
    {
        var renderer = _ctx.Renderer;
        foreach (var pipeline in _instancedPipelines)
            if (pipeline.IsValid) renderer.DestroyPipeline(pipeline);
        foreach (var pipeline in _cutoutPipelines)
            if (pipeline.IsValid) renderer.DestroyPipeline(pipeline);
        foreach (var pipeline in _cutoutInstancedPipelines)
            if (pipeline.IsValid) renderer.DestroyPipeline(pipeline);
        foreach (var pipeline in _gpuPipelines)
            if (pipeline.IsValid) renderer.DestroyPipeline(pipeline);
        _instances.Dispose();
        foreach (var pipeline in _pipelines)
            if (pipeline.IsValid) renderer.DestroyPipeline(pipeline);
        _jointGroup.Dispose();
        renderer.DestroyBuffer(SsaoUniformBuffer);
    }
}
