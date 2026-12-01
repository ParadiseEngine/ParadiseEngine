using System.Numerics;
using System.Runtime.CompilerServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Renders sky, opaque and blended geometry into linear HDR targets.</summary>
/// <remarks>Owns frame resources and reads shadow, SSAO and Forward+ results. SceneColorCapture
/// moves blended geometry to the Transparent stage after capture.</remarks>
public sealed partial class SceneFeature : IRenderFeature
{
    private readonly PbrContext _ctx;
    private VisibilityFrameData _frustum;
    private OcclusionFrameData _occlusion;
    private ShadowFrameData _shadows;
    private PrepassFrameData _prepass;
    private ProbeFrameData _gi;
    private LightGridFrameData _lightCulling;
    private DecalFrameData _decals;
    private InstanceDrawPlan _instancing;
    private GpuDrivenFrameData _gpu;
    private FrameLightingData _lighting;
    private readonly BindGroupLayoutDesc _frameGroupLayout;
    private readonly BindGroupLayoutDesc _lightingGroupLayout;
    private readonly HashSet<int> _materialsSeen = [];

    internal SceneFeature(PbrContext ctx, float specularAaVariance, float specularAaClamp)
    {
        _ctx = ctx;
        SetSpecularAa(specularAaVariance, specularAaClamp);

        _frameGroupLayout = ctx.Programs.Group(1);
        _lightingGroupLayout = ctx.Programs.Group(3); // pre-pass + SSAO uniforms + sky-specular LUT + DFG

        EnsureTargets();
        CreateSky();
        CreateLuts();
    }

    public FeatureDefinition Definition => PbrFeatures.Scene;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Specular anti-aliasing tuning (RenderSettingsData.SpecularAaVariance/Clamp).</summary>
    public void SetSpecularAa(float variance, float clamp)
    {
        _ctx.SpecularAaVariance = variance;
        _ctx.SpecularAaClamp = clamp;
    }

    public void Resize(uint width, uint height) => EnsureTargets();

    private void EnsureTargets()
    {
        // Depth is TextureBinding too, so a capture can pack the opaque depth into the scene
        // color's alpha (read as unfilterable float; never bound while also being written).
        _ctx.Targets.Ensure(PbrTargets.Depth, _ctx.FrameTarget(TextureFormat.Depth32Float));
        _ctx.Targets.Ensure(PbrTargets.Hdr, _ctx.FrameTarget(PbrTargets.HdrFormat));
    }

    public void Setup(in FrameContext frame)
    {
        if (!frame.Blackboard.TryGet(FrameLightingData.Key, out _lighting)) return;
        _frustum = frame.Blackboard.GetOrDefault(VisibilityFrameData.Key, default);
        _occlusion = frame.Blackboard.GetOrDefault(OcclusionFrameData.Key, default);
        _instancing = frame.Blackboard.GetOrDefault(InstanceDrawPlan.Key, default);
        _gpu = frame.Blackboard.GetOrDefault(GpuDrivenFrameData.Key, default);
        _shadows = frame.Blackboard.TryGet(ShadowFrameData.Key, out var shadowsData)
            ? shadowsData : _ctx.Fallbacks.Shadows(frame.Graph);
        _lightCulling = frame.Blackboard.TryGet(LightGridFrameData.Key, out var grid)
            ? grid : _ctx.Fallbacks.LightGrid(frame.Graph);
        _prepass = frame.Blackboard.GetOrDefault(PrepassFrameData.Key, new PrepassFrameData(_ctx.Fallbacks.Ssao));
        _gi = frame.Blackboard.TryGet(ProbeFrameData.Key, out var probes) ? probes : _ctx.Fallbacks.Probes();
        _decals = frame.Blackboard.TryGet(DecalFrameData.Key, out var decals) ? decals : _ctx.Fallbacks.Decals();
        var scene = _ctx.Scene;
        if (scene.HasSkyBackground) UploadSky(scene);

        var graph = frame.Graph;
        var hdr = graph.Texture(PbrTargets.Hdr);
        frame.Blackboard.Publish(PbrResults.SceneColor, hdr);
        var depth = graph.Texture(PbrTargets.Depth);
        var shadows = _shadows.Atlas;
        // The one place the pre-pass is switched off from this side: bind black instead of its
        // targets and, unless another feature reads them, the pass that produces them is unreachable.
        var prepassNormal = frame.Blackboard.GetOrDefault(PbrResults.PrepassNormal, frame.Black);
        var prepassDepth = frame.Blackboard.GetOrDefault(PbrResults.PrepassDepth, frame.Black);
        var rtao = frame.Blackboard.GetOrDefault(PbrResults.RayTracedAo, frame.Black);
        var ssr = frame.Blackboard.GetOrDefault(PbrResults.SsrReflection, frame.Black);
        var giIrradiance = frame.Blackboard.GetOrDefault(PbrResults.GiIrradiance, frame.Black);
        var giVisibility = frame.Blackboard.GetOrDefault(PbrResults.GiVisibility, frame.Black);
        var split = (frame.Requirements & FrameRequirements.SceneColorCapture) != 0;

        // The main HDR pass holds sky + opaque, and the blend bucket too UNLESS capture split it
        // out: a blend material that samples what is behind it needs the opaque half resolved into
        // a sampleable texture first, which cannot happen mid-pass.
        var primed = DeclareDepthPrime(graph, depth, shadows);
        var main = graph.AddRasterPass(split ? "Main.Opaque" : "Main", RenderPassEvent.Opaque)
            .Color(0, hdr, LoadOp.Clear, clear: scene.ClearColor)
            .Depth(depth, primed ? LoadOp.Load : LoadOp.Clear, clear: PbrTargets.FarDepth);
        DeclareCulledReads(main);
        DeclareGroups(main, shadows, prepassNormal, prepassDepth, rtao, ssr, giIrradiance, giVisibility);
        DeclareMaterialReads(graph, main, _ctx.Opaque);
        DeclareGpuMaterialReads(graph, main);
        if (!split) DeclareMaterialReads(graph, main, _ctx.Blend);
        main.Record(this, split ? RecordOpaque : RecordAll);

        if (split)
        {
            // Load/Load back onto the same HDR + depth: blend pipelines already read-not-write
            // depth, so this is exactly the state they expect mid-pass.
            var blend = graph.AddRasterPass("Main.Blend", RenderPassEvent.Transparent)
                .Color(0, hdr, LoadOp.Load, clear: scene.ClearColor)
                .Depth(depth, LoadOp.Load, clear: PbrTargets.FarDepth);
            DeclareGroups(blend, shadows, prepassNormal, prepassDepth, rtao, ssr, giIrradiance, giVisibility);
            DeclareMaterialReads(graph, blend, _ctx.Blend);
            blend.Record(this, RecordBlend);
        }
    }

    /// <summary>The GPU-written draw arguments and culled instances opaque draws consume.</summary>
    private void DeclareCulledReads(FrameGraph.PassBuilder pass)
    {
        if (_occlusion.Active) pass.Reads(_occlusion.Arguments);
        var culled = _instancing.Culled;
        if (culled.Active) pass.Reads(culled.Arguments).Reads(culled.VisibleInstances);
        if (!_gpu.Active) return;
        pass.Reads(_gpu.Arguments)
            .BindGroup(0, "PbrGpuInstances", ShaderPrograms.FindGroup(_ctx.Programs.Instanced, 0),
            [
                GraphBinding.Buffer(0, _ctx.DrawUniformRing, 0, (ulong)Unsafe.SizeOf<DrawUniformsGpu>()),
                GraphBinding.TrackedBuffer(1, _gpu.Draws, 0, _gpu.DrawBytes),
                GraphBinding.TrackedBuffer(2, _gpu.Visible, 0, _gpu.VisibleBytes),
            ]);
    }

    /// <summary>The camera's GPU-driven groups of <paramref name="view"/>, drawn shaded or, for depth priming, depth-only.</summary>
    /// <remarks>Consecutive groups sharing a pipeline, a material and buffers draw as one run.</remarks>
    private void EncodeGpuGroups(ref PassRecording pass, bool prime, int view)
    {
        if (!_gpu.Active) return;
        ref var encoder = ref pass.Encoder;
        encoder.SetBindGroup(0, pass.BindGroup(0));
        pass.SetBindGroup(1);
        if (!prime) pass.SetBindGroup(3);
        var groups = _gpu.Groups.Span;
        var activePipeline = default(PipelineHandle);
        var boundMaterial = -1;
        for (var first = 0; first < groups.Length;)
        {
            var group = groups[first];
            var pipeline = GpuPipeline(group, prime);
            var end = first + 1;
            while (end < groups.Length && GpuPipeline(groups[end], prime) == pipeline
                && (prime || groups[end].Primitive.MaterialId == group.Primitive.MaterialId)
                && GpuDrivenFrameData.SameGeometry(groups[end], group))
                end++;
            var count = end - first;
            first = end;
            if (!pipeline.IsValid) continue;
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            var material = group.Primitive.MaterialId;
            if (!prime && boundMaterial != material)
            {
                encoder.SetBindGroup(2, _ctx.Materials.GetBindGroup(material));
                boundMaterial = material;
            }
            encoder.SetGeometry(group);
            var calls = _gpu.Draw(ref encoder, view, end - count, count);
            if (prime) continue;
            for (var call = 0; call < calls; call++) _ctx.Frame.DrawStatistics.CountIndirectDraw();
        }
    }

    /// <summary>The pipeline a GPU-driven group draws with in the main pass or depth priming; none for a priming non-occluder.</summary>
    private PipelineHandle GpuPipeline(in GpuDrawGroup group, bool prime) => prime
        ? _ctx.Materials.IsOccluder(group.Primitive.MaterialId)
            ? _ctx.Programs.GetDepthPrime(instanced: true, skinned: false, group.Facing) : default
        : _ctx.Programs.GetInstancedPipeline(group.ProgramId, skinned: false, BlendMode.Opaque, group.Facing);

    private void DeclareGpuMaterialReads(FrameGraph graph, FrameGraph.PassBuilder pass)
    {
        if (!_gpu.Active) return;
        var targets = _ctx.Targets;
        foreach (var group in _gpu.Groups.Span)
        {
            var material = group.Primitive.MaterialId;
            if (!_materialsSeen.Add(material)) continue;
            foreach (var target in _ctx.Materials.TargetsOf(material))
                if (targets.Contains(target)) pass.Reads(graph.Texture(target));
        }
    }

    /// <summary>Whether occlusion culling may keep the draw at <paramref name="first"/> batched.</summary>
    /// <remarks>GPU-culled batches need the plan's culled instances; without them every original
    /// draw keeps its own indirect record.</remarks>
    private int OpaqueBatchCount(int first, bool visible) =>
        !visible || (_occlusion.Active && !_instancing.Culled.Active) ? 1 : _instancing.Batch(opaque: true, first).Count;

    /// <summary>The occlusion-culled draw of a single opaque draw or of a batch starting there.</summary>
    private DrawIndexedIndirectCommand CulledDraw(int first, int count) => count > 1
        ? _instancing.Culled.Command(first)
        : new DrawIndexedIndirectCommand(_occlusion.IndirectBuffer, (ulong)first * _occlusion.Stride);

    /// <summary>The frame targets the bucket's materials follow, declared as reads of the pass
    /// that draws them. Group 2 is the material's own, which the graph does not build, so these
    /// are the reads that cannot be derived from a binding — but they are derived from the
    /// material cache's records rather than written by hand, so a material that follows a target
    /// nobody thought about is still an edge. A target that does not exist this frame is bound as
    /// black and reads nothing.</summary>
    private void DeclareMaterialReads(FrameGraph graph, FrameGraph.PassBuilder pass, List<FrameDraw> bucket)
    {
        _materialsSeen.Clear();
        var materials = _ctx.Materials;
        var targets = _ctx.Targets;
        foreach (var (_, primitive, _) in bucket)
        {
            if (!_materialsSeen.Add(primitive.MaterialId)) continue;
            foreach (var target in materials.TargetsOf(primitive.MaterialId))
                if (targets.Contains(target)) pass.Reads(graph.Texture(target));
        }
    }

    /// <summary>Groups 1 and 3 of the main program, shared by every pass that draws scene geometry.</summary>
    private void DeclareGroups(FrameGraph.PassBuilder pass, GraphTexture shadows, GraphTexture prepassNormal, GraphTexture prepassDepth,
        GraphTexture rtao, GraphTexture ssr, GraphTexture giIrradiance, GraphTexture giVisibility)
    {
        DeclareFrameGroup(pass, shadows);
        DeclareLightingGroup(pass, prepassNormal, prepassDepth, rtao, ssr, giIrradiance, giVisibility);
    }

    /// <summary>Group 1, the frame's lighting, shadows, joint palette and decals.</summary>
    /// <remarks>Its buffers grow, so their sizes are read here each frame and a grown buffer is a
    /// different group by content.</remarks>
    private void DeclareFrameGroup(FrameGraph.PassBuilder pass, GraphTexture shadows) =>
        pass.BindGroup(1, "PbrFrameGroup", _frameGroupLayout,
        [
            GraphBinding.TrackedBuffer(0, _lighting.Uniforms, 0, _lighting.BufferBytes),
            GraphBinding.TextureArray(1, shadows),
            GraphBinding.Sampler(2, _shadows.Sampler),
            GraphBinding.TrackedBuffer(3, _lightCulling.Masks, 0, _lightCulling.BufferBytes),
            GraphBinding.Buffer(4, _ctx.JointBuffer, 0, _ctx.JointBufferBytes),
            GraphBinding.Buffer(5, _decals.UniformBuffer, 0, 16),
            GraphBinding.Buffer(6, _decals.DecalBuffer, 0, _decals.DecalBufferBytes),
            GraphBinding.View(7, _decals.TextureView),
            GraphBinding.Sampler(8, _decals.Sampler),
        ]);

    private void DeclareLightingGroup(FrameGraph.PassBuilder pass, GraphTexture prepassNormal, GraphTexture prepassDepth,
        GraphTexture rtao, GraphTexture ssr, GraphTexture giIrradiance, GraphTexture giVisibility) =>
        pass.BindGroup(3, "PbrLightingGroup", _lightingGroupLayout,
        [
            GraphBinding.Buffer(0, _prepass.SsaoUniformBuffer, 0, (ulong)Unsafe.SizeOf<SsaoUniformsGpu>()),
            GraphBinding.Texture(1, prepassNormal),
            GraphBinding.View(2, _skySpecLutView),
            GraphBinding.Sampler(3, _skySpecSampler),
            GraphBinding.View(4, _dfgLutView),
            GraphBinding.Texture(5, prepassDepth),
            GraphBinding.Texture(6, rtao),
            GraphBinding.Texture(7, giIrradiance),
            GraphBinding.Texture(8, giVisibility),
            GraphBinding.Buffer(9, _gi.VolumeBuffer, 0, _gi.VolumeBufferBytes),
            GraphBinding.Buffer(10, _gi.ShadingStateBuffer, 0, _gi.ShadingStateBufferBytes),
            GraphBinding.Sampler(11, _gi.Sampler),
            GraphBinding.Texture(12, ssr),
        ]);

    private static void RecordAll(SceneFeature self, ref PassRecording pass, int _)
    {
        RecordOpaque(self, ref pass, 0);
        self.EncodeBucket(ref pass, self._ctx.Blend, BlendMode.AlphaBlend);
    }

    private static void RecordOpaque(SceneFeature self, ref PassRecording pass, int _)
    {
        self.RecordSky(ref pass);
        self.EncodeBucket(ref pass, self._ctx.Opaque, BlendMode.Opaque);
        if (!self._gpu.Occlusion)
        {
            self.EncodeGpuGroups(ref pass, prime: false, GpuDrivenFrameData.CameraView);
            return;
        }
        self.EncodeGpuGroups(ref pass, prime: false, GpuDrivenFrameData.FirstPhaseView);
        self.EncodeGpuGroups(ref pass, prime: false, GpuDrivenFrameData.SecondPhaseView);
    }

    // The blend bucket continues the SAME draw ring the opaque bucket filled.
    private static void RecordBlend(SceneFeature self, ref PassRecording pass, int _) =>
        self.EncodeBucket(ref pass, self._ctx.Blend, BlendMode.AlphaBlend);

    private void EncodeBucket(
        ref PassRecording pass,
        List<FrameDraw> bucket,
        BlendMode blend)
    {
        if (bucket.Count == 0) return;

        // Pipeline is chosen per draw (rigid vs skinned need different vertex layouts, and a
        // material may select a custom program) but only re-set on a change, so an all-rigid
        // stock-material bucket still issues exactly one SetPipeline. Bind groups persist across
        // SetPipeline within a pass — every pipeline shares the built-in groups 1/3; group 0
        // is rebound for each draw because the instanced layout also carries instance storage.
        var activePipeline = default(PipelineHandle);
        ref var encoder = ref pass.Encoder;
        pass.SetBindGroup(1);
        pass.SetBindGroup(3);

        var ctx = _ctx;
        var materials = ctx.Materials;
        for (var first = 0; first < bucket.Count;)
        {
            var draw = bucket[first];
            var primitive = draw.Primitive;
            var opaque = blend == BlendMode.Opaque;
            var visible = opaque ? _frustum.OpaqueVisible(first) : _frustum.BlendVisible(first);
            // Occlusion decides on the GPU how many instances an opaque draw or batch draws.
            var indirect = opaque && _occlusion.Active;
            var batch = _instancing.Batch(opaque, first);
            var count = opaque ? OpaqueBatchCount(first, visible) : visible ? batch.Count : 1;
            // Vertex stride follows the uploaded stream even when no palette is assigned.
            var skinned = primitive.Skinned;
            var programId = materials.GetProgramId(primitive.MaterialId);
            if (skinned && programId != 0)
                throw new InvalidOperationException(
                    $"Material program {programId} is rigid-only, but it is assigned to a skinned primitive. " +
                    "Custom material programs do not support the skinned vertex path (v1).");
            var facing = materials.FacingOf(draw);
            var pipeline = count > 1 ? batch.Pipeline
                : skinned ? ctx.Programs.GetSkinned(blend, facing) : ctx.Programs.Get(programId, blend, facing);
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }

            var slot = (blend == BlendMode.Opaque ? 0 : ctx.Opaque.Count) + first;
            var originalIndex = first;
            first += count;
            if (!visible) continue;
            if (count > 1) encoder.SetBindGroup(0, _instancing.GroupFor(opaque));
            else encoder.SetBindGroup(0, ctx.DrawGroup, dynamicOffset: (uint)(slot * ctx.DrawStride));
            encoder.SetBindGroup(2, materials.GetBindGroup(primitive.MaterialId));
            encoder.SetGeometry(primitive);
            if (indirect)
                encoder.DrawIndexedIndirect(CulledDraw(originalIndex, count));
            else
                encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, (uint)count, 0, 0,
                    count > 1 ? (uint)slot : 0));
            _ctx.Frame.DrawStatistics.CountDraw(count);
        }
    }

    public void Dispose()
    {
        DisposeSky();
        DisposeLuts();
    }
}
