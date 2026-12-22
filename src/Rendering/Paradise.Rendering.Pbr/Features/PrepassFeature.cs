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
public sealed class PrepassFeature : IRenderFeature, IEngineProgramUser
{
    private const string Program = "Shaders.depthNormalPrepass";
    private const string InstancedProgram = "Shaders.depthNormalPrepassInstanced";
    private const string CutoutProgram = "Shaders.depthNormalPrepassCutout";
    private const string CutoutInstancedProgram = "Shaders.depthNormalPrepassCutoutInstanced";
    private const string GpuProgram = "Shaders.depthNormalPrepassGpu";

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
    private ShaderProgramDesc _program;
    private readonly PipelineHandle[] _pipelines = new PipelineHandle[PipelineVariants.Count];
    private readonly JointBinding _jointGroup;

    internal PrepassFeature(PbrContext ctx)
    {
        _ctx = ctx;
        var renderer = ctx.Renderer;
        _instances = new DepthInstanceBuffer<DrawUniformsGpu>(renderer, "PbrPrepassInstances");

        // Reuses the main draw ring/group (its group 0 is the same DrawUniforms, made
        // dynamic-offset). Reflection declares the full stream while this pass reads position and normal.
        _program = ShaderPrograms.WithDynamicDrawRing(ctx.Shaders.Load(Program));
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
            _gpuProgram ??= _ctx.Shaders.Load(GpuProgram);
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
        var frameGroup = _jointGroup.Group;
        encoder.SetBindGroup(1, frameGroup);
        var activePipeline = default(PipelineHandle);
        var boundMaterial = -1;
        for (var i = 0; i < ctx.Opaque.Count; i++)
        {
            if (!_visibility.OpaqueVisible(i)) continue;
            var primitive = ctx.Opaque[i].Primitive;
            var facing = ctx.Materials.FacingOf(ctx.Opaque[i]);
            var variant = PipelineVariants.Index(primitive.Skinned, facing);
            var cutout = ctx.Materials.IsCutout(primitive.MaterialId);
            // A surface shader that places its vertices or cuts its material out draws with its own program.
            var surface = ctx.Materials.SurfaceDepthProgram(primitive.MaterialId);
            var pipeline = surface != 0 ? ctx.Programs.GetSurfacePrepass(surface, instanced: false, primitive.Skinned, facing, cutout)
                : cutout ? CutoutPipeline(variant) : Pipeline(variant);
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            var group = surface != 0 ? ctx.SurfaceFrameGroup : _jointGroup.Group;
            if (frameGroup != group)
            {
                encoder.SetBindGroup(1, group);
                frameGroup = group;
            }
            if ((cutout || surface != 0) && boundMaterial != primitive.MaterialId)
            {
                encoder.SetBindGroup(2, ctx.Materials.GetDepthBindGroup(primitive.MaterialId));
                boundMaterial = primitive.MaterialId;
            }
            encoder.SetBindGroup(0, ctx.DrawGroup, dynamicOffset: (uint)(i * ctx.DrawStride));
            encoder.SetGeometry(primitive);
            encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
            DrawCalls++;
        }
    }

    private void RecordInstanced(ref PassRecording pass)
    {
        if (_instancedProgram is null)
        {
            _instancedProgram = _ctx.Shaders.Load(InstancedProgram);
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
            _batches.Add(i, DepthGeometry.Of(draw.Primitive, _ctx.Frame.IsSkinned(draw), _ctx.Materials.FacingOf(draw), _ctx.Materials),
                reorder: false);
        }
        ref var encoder = ref pass.Encoder;
        var frameGroup = _jointGroup.Group;
        encoder.SetBindGroup(1, frameGroup);
        var activePipeline = default(PipelineHandle);
        foreach (var batch in _batches.Batches)
        {
            var geometry = batch.Geometry;
            var variant = PipelineVariants.Index(geometry.SkinnedStream, geometry.Facing);
            var surface = geometry.Surface != 0;
            var pipeline = surface
                ? _ctx.Programs.GetSurfacePrepass(geometry.Surface, instanced: true, geometry.SkinnedStream, geometry.Facing,
                    _ctx.Materials.IsCutout(geometry.Cutout))
                : geometry.IsCutout ? CutoutInstancedPipeline(variant) : InstancedPipeline(variant);
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            var group = surface ? _ctx.SurfaceFrameGroup : _jointGroup.Group;
            if (frameGroup != group)
            {
                encoder.SetBindGroup(1, group);
                frameGroup = group;
            }
            if (geometry.IsCutout) encoder.SetBindGroup(2, _ctx.Materials.GetDepthBindGroup(geometry.Cutout));
            var first = _instances.Count;
            for (var index = batch.First; index >= 0; index = _batches.Next(index))
                _instances.Staging[_instances.Count++] = _ctx.Frame.GetUniforms(_ctx.Opaque[index]);
            encoder.SetBindGroup(0, surface ? _instances.GroupFor(MaterialPrograms.SurfaceDepthInstancesGroup) : _instances.Group);
            encoder.SetGeometry(geometry);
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
        DrawCalls += _gpu.DrawGroups(ref encoder, GpuDrivenFrameData.CameraView, new GpuPipelines(this));
    }

    private readonly struct GpuPipelines(PrepassFeature feature) : IGpuGroupPipelines
    {
        public static PbrGeometryPass Pass => PbrGeometryPass.Prepass;

        public PipelineHandle Pipeline(in GpuDrawGroup group) => feature.GpuPipeline(group.Facing);
    }

    private PipelineHandle GpuPipeline(Facing facing)
    {
        ref var pipeline = ref _gpuPipelines[PipelineVariants.FacingIndex(facing)];
        if (!pipeline.IsValid) pipeline = CreateVariant(_gpuProgram!, skinned: false, facing);
        return pipeline;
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
        _cutoutProgram ??= CutoutLayout(_ctx.Shaders.Load(CutoutProgram));
        ref var pipeline = ref _cutoutPipelines[variant];
        if (!pipeline.IsValid) pipeline = CreateVariant(_cutoutProgram, PipelineVariants.IsSkinned(variant), PipelineVariants.Facing(variant));
        return pipeline;
    }

    private PipelineHandle CutoutInstancedPipeline(int variant)
    {
        _cutoutInstancedProgram ??= ShaderPrograms.WithMaterialGroup(_ctx.Shaders.Load(CutoutInstancedProgram), _ctx.Programs.Group(2));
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

    private ShaderProgramDesc CutoutLayout(ShaderProgramDesc program) =>
        ShaderPrograms.WithMaterialGroup(ShaderPrograms.WithDynamicDrawRing(program), _ctx.Programs.Group(2));

    /// <summary>Destroys the pipelines built from a replaced program, which rebuild from it on their next use, but for
    /// the one the constructor builds ahead of its use, which it builds again now.</summary>
    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        switch (name)
        {
            case Program:
                var laidOut = ShaderPrograms.WithDynamicDrawRing(program);
                var warmed = PipelineVariants.Index(skinned: false, default);
                EnginePrograms.Swap(_ctx.Renderer, ref _pipelines[warmed], CreateVariant(laidOut, skinned: false, default));
                _program = laidOut;
                DestroyPipelines(_pipelines, keep: warmed);
                break;
            case InstancedProgram when _instancedProgram is not null:
                _instancedProgram = program;
                DestroyPipelines(_instancedPipelines);
                break;
            case CutoutProgram when _cutoutProgram is not null:
                _cutoutProgram = CutoutLayout(program);
                DestroyPipelines(_cutoutPipelines);
                break;
            case CutoutInstancedProgram when _cutoutInstancedProgram is not null:
                _cutoutInstancedProgram = ShaderPrograms.WithMaterialGroup(program, _ctx.Programs.Group(2));
                DestroyPipelines(_cutoutInstancedPipelines);
                break;
            case GpuProgram when _gpuProgram is not null:
                _gpuProgram = program;
                DestroyPipelines(_gpuPipelines);
                break;
        }
    }

    private void DestroyPipelines(PipelineHandle[] pipelines, int keep = -1)
    {
        for (var i = 0; i < pipelines.Length; i++)
        {
            if (i == keep) continue;
            if (pipelines[i].IsValid) _ctx.Renderer.DestroyPipeline(pipelines[i]);
            pipelines[i] = default;
        }
    }

    public void Dispose()
    {
        DestroyPipelines(_instancedPipelines);
        DestroyPipelines(_cutoutPipelines);
        DestroyPipelines(_cutoutInstancedPipelines);
        DestroyPipelines(_gpuPipelines);
        _instances.Dispose();
        DestroyPipelines(_pipelines);
        _jointGroup.Dispose();
        _ctx.Renderer.DestroyBuffer(SsaoUniformBuffer);
    }
}
