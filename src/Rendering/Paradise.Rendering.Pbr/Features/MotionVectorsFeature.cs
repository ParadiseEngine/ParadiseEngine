using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>What the motion vectors of a frame say beside their texture, published with it.</summary>
/// <param name="HistoryReady">Whether they reproject into the frame before. A consumer that works out motion of its own, for the sky or for
/// blended surfaces, drops its history with theirs where they do not.</param>
internal readonly record struct MotionFrameData(bool HistoryReady)
{
    public static FrameDataKey<MotionFrameData> Key { get; } = new("Pbr.MotionVectors.Frame");
}

/// <summary>Rasterizes camera, object and skinned motion for the opaque scene.</summary>
/// <remarks>XY is current UV minus previous UV, with a top-left origin and projection jitter
/// included. A temporal consumer samples at current UV minus XY, compares its saved depth with
/// Z (previous device depth), and rejects W = 0. Background and transparent geometry have no
/// history. Blended geometry conservatively rejects history over its full visible triangles.
/// CPU-deformed vertices and custom vertex displacement need their own motion pass. CPU-path draws the
/// camera's frustum culled are not drawn: they cover no texel. History is still kept for every opaque draw.</remarks>
public sealed partial class MotionVectorsFeature : IRenderFeature, IEngineProgramUser
{
    private readonly PbrContext _ctx;
    private readonly MotionHistory _history = new();
    private ShaderProgramDesc? _gpuProgram;
    // Indexed by PipelineVariants.FacingIndex, for the GPU-driven groups.
    private readonly PipelineHandle[] _gpuPipelines = new PipelineHandle[PipelineVariants.Facings];
    private BufferHandle _gpuView;
    private GpuDrivenFrameData _gpu;
    private VisibilityFrameData _visibility;
    private ShaderProgramDesc? _program;
    // Indexed by PipelineVariants.Index(skinned, facing): motion is written for the faces the scene shows.
    private readonly PipelineHandle[] _pipelines = new PipelineHandle[PipelineVariants.Count];
    private DrawRing? _drawRing;
    private readonly DepthBatching _batches = new();
    private readonly DepthInstanceBuffer<MotionDrawGpu> _instances;
    private ShaderProgramDesc? _instancedProgram;
    // Indexed by PipelineVariants.Index(skinned, facing), as _pipelines.
    private readonly PipelineHandle[] _instancedPipelines = new PipelineHandle[PipelineVariants.Count];
    private BufferHandle _previousJoints;
    private BindGroupHandle _jointGroup;
    private Matrix4x4[] _jointSnapshot = [];
    private int _jointCount;
    private int _pendingJointCount;
    private int _jointGeneration = -1;
    private int _drawCount;
    private bool _recorded;
    // Displacing surface shaders' draws (MaterialPrograms.GetSurfaceMotion): their records one draw at a time, the
    // group over the frame and both palettes, and the seconds of the frame that became the previous one.
    private DrawRing? _surfaceDraws;
    private int _surfaceDrawCount;
    private FrameBinding? _surfaceFrame;
    private BindGroupHandle _boundFrame;
    private float _historyTime;

    internal MotionVectorsFeature(PbrContext ctx)
    {
        _ctx = ctx;
        _instances = new DepthInstanceBuffer<MotionDrawGpu>(ctx.Renderer, "PbrMotionInstances");
        _historyDraws = new DepthInstanceBuffer<SurfaceHistoryDrawGpu>(ctx.Renderer, "PbrSurfaceHistoryDraws");
    }

    public FeatureDefinition Definition => PbrFeatures.MotionVectors;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether this frame can reproject into the preceding rendered frame.</summary>
    public bool HistoryReady { get; private set; }

    /// <summary>The current motion target, or an invalid handle while motion is disabled.</summary>
    public TextureViewHandle View { get; private set; }

    /// <summary>The draw calls the last frame's CPU-path buckets issued, GPU-driven groups excluded.</summary>
    public int DrawCalls { get; private set; }

    /// <summary>The draw calls instancing saved the last frame's CPU-path buckets.</summary>
    public int SavedDrawCalls { get; private set; }

    /// <summary>Whether a frame with instancing on draws its CPU-path buckets in instanced batches; the parity
    /// tests turn it off to draw the same frame one draw per item.</summary>
    internal bool BatchingEnabled { get; set; } = true;

    /// <summary>Rejects history on the next frame; use for camera cuts without replacing the scene.</summary>
    public void ResetHistory()
    {
        _history.Reset();
        HistoryReady = false;
    }

    public void Resize(uint width, uint height)
    {
        ResetHistory();
        View = default;
    }

    public void OnEnabledChanged(bool enabled)
    {
        ResetHistory();
        if (!enabled) View = default;
    }

    public void Setup(in FrameContext frame)
    {
        _recorded = false;
        _historyDrawn = false;
        _drawCount = 0;
        _surfaceDrawCount = 0;
        _instances.Count = 0;
        DrawCalls = SavedDrawCalls = 0;
        if (!_ctx.Scene.MotionVectors.Enabled && (frame.Requirements & FrameRequirements.MotionVectors) == 0)
        {
            ResetHistory();
            _historyKept = false;
            View = default;
            return;
        }

        EnsureResources();
        if (_jointGeneration != _ctx.JointGeneration) RebuildJoints();
        _drawRing!.EnsureCapacity(_ctx.DrawCapacity);
        if (_ctx.Materials.HasSurfaceShaders)
        {
            _surfaceDraws ??= new DrawRing(_ctx.Renderer, "PbrMotionSurfaceDrawRing", MaterialPrograms.SurfaceMotionDrawGroup,
                (uint)Unsafe.SizeOf<MotionDrawGpu>());
            _surfaceDraws.EnsureCapacity(_ctx.DrawCapacity);
        }
        _ctx.Targets.Ensure(PbrTargets.MotionVectors, _ctx.RenderSizeTarget(TextureFormat.Rgba16Float));
        _ctx.Targets.Ensure(PbrTargets.MotionDepth, _ctx.RenderSizeTarget(TextureFormat.Depth32Float));
        // View is public, so its producer and store must survive even without an in-graph consumer.
        _ctx.Targets.Export(PbrTargets.MotionVectors);
        View = _ctx.Targets.View(PbrTargets.MotionVectors);
        HistoryReady = _history.Begin(_ctx.Scene);
        var output = frame.Graph.Texture(PbrTargets.MotionVectors);
        var pass = frame.Graph.AddRasterPass("MotionVectors.Geometry", RenderPassEvent.AfterPrepass, offset: 1)
            .Color(0, output, LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 0f))
            .Depth(frame.Graph.Texture(PbrTargets.MotionDepth), LoadOp.Clear, clear: PbrTargets.FarDepth);
        _gpu = frame.Blackboard.GetOrDefault(GpuDrivenFrameData.Key, default);
        // Frustum culling only, as in the prepass: a draw it rejects lies wholly outside one clip plane, so it
        // rasterizes nothing. Occlusion's verdict exists only on the GPU, in the main pass's indirect records.
        _visibility = frame.Blackboard.GetOrDefault(VisibilityFrameData.Key, default);
        if (_gpu.Active) DeclareGpuGroup(pass);
        pass.Record(this, Record);
        DeclareHistory(frame);
        frame.Blackboard.Publish(PbrResults.MotionVectors, output);
        frame.Blackboard.Publish(MotionFrameData.Key, new MotionFrameData(HistoryReady));
    }

    /// <summary>Group 0 of the GPU-driven motion program, over this frame's instance store and camera view.</summary>
    private void DeclareGpuGroup(FrameGraph.PassBuilder pass)
    {
        if (_gpuProgram is null)
        {
            _gpuProgram = _ctx.Shaders.Load(GpuProgram);
            ShaderStruct.VerifyUniform<MotionViewGpu>(_gpuProgram, "motionView");
            _gpuView = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrGpuMotionView", (ulong)Unsafe.SizeOf<MotionViewGpu>(),
                BufferUsage.Uniform | BufferUsage.CopyDst));
        }
        var uniforms = new MotionViewGpu
        {
            PreviousViewProj = _history.ViewProjection,
            Frame = _gpu.Frame,
            HistoryReady = HistoryReady ? 1u : 0u,
        };
        _ctx.Renderer.UpdateBuffer<MotionViewGpu>(_gpuView, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        pass.Reads(_gpu.Arguments)
            .BindGroup(0, "PbrGpuMotion", ShaderPrograms.FindGroup(_gpuProgram, 0),
            [
                GraphBinding.Buffer(0, _gpuView, 0, (ulong)Unsafe.SizeOf<MotionViewGpu>()),
                GraphBinding.TrackedBuffer(1, _gpu.Draws, 0, _gpu.DrawBytes),
                GraphBinding.Buffer(2, _gpu.PreviousModelBuffer, 0, _gpu.PreviousModelBytes),
                GraphBinding.Buffer(3, _gpu.InstanceBuffer, 0, _gpu.InstanceBytes),
                GraphBinding.TrackedBuffer(4, _gpu.Visible, 0, _gpu.VisibleBytes),
            ]);
    }

    private static void RecordGpuGroups(MotionVectorsFeature self, ref PassRecording pass)
    {
        if (!self._gpu.Active) return;
        ref var encoder = ref pass.Encoder;
        encoder.SetBindGroup(0, pass.BindGroup(0));
        self._gpu.DrawGroups(ref encoder, GpuDrivenFrameData.CameraView, new GpuPipelines(self));
    }

    private readonly struct GpuPipelines(MotionVectorsFeature feature) : IGpuGroupPipelines
    {
        public static PbrGeometryPass Pass => PbrGeometryPass.MotionVectors;
        public PipelineHandle Pipeline(in GpuDrawGroup group) => feature.GpuPipeline(group.Facing);
    }

    private PipelineHandle GpuPipeline(Facing facing)
    {
        facing = facing.DepthOnly;
        ref var pipeline = ref _gpuPipelines[PipelineVariants.FacingIndex(facing)];
        if (!pipeline.IsValid)
            pipeline = _ctx.Renderer.CreatePipeline(_gpuProgram!, TextureFormat.Rgba16Float,
                depthStencilFormat: TextureFormat.Depth32Float, depthWriteEnabled: true, depthCompare: PbrTargets.NearerDepth,
                cullMode: facing.Cull, frontFace: facing.FrontFace);
        return pipeline;
    }

    void IEngineProgramUser.WarmUp() => EnsureResources();

    private void EnsureResources()
    {
        if (_program is not null) return;
        var renderer = _ctx.Renderer;
        _program = ShaderPrograms.WithDynamicDrawRing(_ctx.Shaders.Load(Program));
        ShaderStruct.VerifyUniform<MotionDrawGpu>(_program, "motion");
        _pipelines[PipelineVariants.Index(skinned: false, default)] = CreatePipeline(skinned: false, default);
        _drawRing = new DrawRing(renderer, "PbrMotionDrawRing", ShaderPrograms.FindGroup(_program, 0),
            (uint)Unsafe.SizeOf<MotionDrawGpu>());
    }

    /// <summary>(Re)builds the previous-pose palette and the group over both palettes at the current
    /// palette size. A grown palette has no previous pose for its new slots, so history restarts.</summary>
    private void RebuildJoints()
    {
        var renderer = _ctx.Renderer;
        if (_jointGroup.IsValid) renderer.DestroyBindGroup(_jointGroup);
        if (_previousJoints.IsValid) renderer.DestroyBuffer(_previousJoints);
        _previousJoints = renderer.CreateBuffer(new BufferDesc("PbrMotionPreviousJoints", _ctx.JointBufferBytes,
            BufferUsage.Storage | BufferUsage.CopyDst));
        _jointSnapshot = new Matrix4x4[_ctx.JointCapacity];
        _jointCount = 0;
        _pendingJointCount = 0;
        _jointGroup = renderer.CreateBindGroup(new BindGroupDesc("PbrMotionJoints", ShaderPrograms.FindGroup(_program!, 1),
        new[] {
            BindGroupEntryDesc.ForBuffer(0, _ctx.JointBuffer, 0, _ctx.JointBufferBytes),
            BindGroupEntryDesc.ForBuffer(1, _previousJoints, 0, _ctx.JointBufferBytes),
        }));
        _jointGeneration = _ctx.JointGeneration;
        _history.Reset();
    }

    private PipelineHandle CreatePipeline(bool skinned, Facing facing) => CreatePipeline(_program!, skinned, facing);

    private PipelineHandle CreatePipeline(ShaderProgramDesc program, bool skinned, Facing facing) => _ctx.Renderer.CreatePipeline(
        program, TextureFormat.Rgba16Float, depthStencilFormat: TextureFormat.Depth32Float,
        depthWriteEnabled: true, depthCompare: PbrTargets.NearerDepth,
        vertexEntryPoint: skinned ? "vertexMainSkinned" : "vertexMain", cullMode: facing.Cull, frontFace: facing.FrontFace);

    private PipelineHandle Pipeline(bool skinned, Facing facing)
    {
        facing = facing.DepthOnly;
        ref var pipeline = ref _pipelines[PipelineVariants.Index(skinned, facing)];
        if (!pipeline.IsValid) pipeline = CreatePipeline(skinned, facing);
        return pipeline;
    }

    private static void Record(MotionVectorsFeature self, ref PassRecording pass, int _)
    {
        self._recorded = true;
        self._boundFrame = self._jointGroup;
        pass.Encoder.SetBindGroup(1, self._jointGroup);
        if (self._ctx.Frame.InstancingEnabled && self.BatchingEnabled)
        {
            // Opaque draws keep their order, so the first of two at equal depth still wins. Blended
            // ones regroup: each writes zero wherever it passes the depth test, so which of them
            // passes last cannot change a texel, and the depth left is the nearest whatever the order.
            self.RecordBatches(ref pass, self._ctx.Opaque, self._visibility.Opaque.Span, includeHistory: true, reorder: false);
            RecordGpuGroups(self, ref pass);
            self.RecordBatches(ref pass, self._ctx.Blend, self._visibility.Blend.Span, includeHistory: false, reorder: true);
            return;
        }
        self.RecordBucket(ref pass, self._ctx.Opaque, self._visibility.Opaque.Span, includeHistory: true);
        RecordGpuGroups(self, ref pass);
        self.RecordBucket(ref pass, self._ctx.Blend, self._visibility.Blend.Span, includeHistory: false);
    }

    /// <summary>Whether the camera keeps a bucket's draw; an empty list, where frustum culling did not run, keeps all.</summary>
    private static bool Visible(ReadOnlySpan<bool> visible, int index) => visible.IsEmpty || visible[index];

    private void RecordBucket(ref PassRecording pass, List<FrameDraw> bucket, ReadOnlySpan<bool> visible, bool includeHistory)
    {
        ref var encoder = ref pass.Encoder;
        var activePipeline = default(PipelineHandle);
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        for (var i = 0; i < bucket.Count; i++)
        {
            if (!Visible(visible, i)) continue;
            var item = bucket[i];
            if (!includeHistory && KeepsBehind(item)) continue;
            var primitive = item.Primitive;
            var surface = SurfaceOf(primitive);
            var pipeline = surface != 0
                ? _ctx.Programs.GetSurfaceMotion(surface, instanced: false, primitive.Skinned, _ctx.Materials.FacingOf(item))
                : Pipeline(primitive.Skinned, _ctx.Materials.FacingOf(item));
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                BindFrame(ref encoder, surface);
                activePipeline = pipeline;
            }
            if (surface != 0)
            {
                RecordSurfaceDraw(ref encoder, item, objects, includeHistory);
                continue;
            }
            var draw = Motion(item, objects, includeHistory);
            var offset = _drawCount++ * (int)_ctx.DrawStride;
            MemoryMarshal.Write(_drawRing!.Staging.AsSpan(offset), in draw);
            encoder.SetBindGroup(0, _drawRing!.Group, dynamicOffset: (uint)offset);
            encoder.SetGeometry(primitive);
            encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
            DrawCalls++;
        }
    }

    /// <summary>Draws a bucket in batches of one geometry, vertex stream and facing, each instance's record at
    /// its place in the instance buffer.</summary>
    /// <param name="reorder">Whether a draw may join an earlier batch than the last, past draws of other geometry.</param>
    /// <remarks>A culled draw is left out before batching, so a run goes on past it: it writes nothing for the order to keep.</remarks>
    private void RecordBatches(ref PassRecording pass, List<FrameDraw> bucket, ReadOnlySpan<bool> visible, bool includeHistory,
        bool reorder)
    {
        if (bucket.Count == 0) return;
        EnsureInstancedProgram();
        // Sized for both buckets at once, so the blended bucket never replaces the opaque one's staging.
        _instances.EnsureCapacity(_ctx.Frame.DrawCount, _instancedProgram!);
        _batches.Clear(bucket.Count);
        for (var i = 0; i < bucket.Count; i++)
        {
            if (!Visible(visible, i)) continue;
            var draw = bucket[i];
            if (!includeHistory && KeepsBehind(draw)) continue;
            // The pass reads no SV_IsFrontFace, so the facing only splits batches where it culls. A displacing surface's
            // draws batch only with its material's, which they bind.
            var surface = SurfaceOf(draw.Primitive);
            _batches.Add(i, DepthGeometry.From(draw.Primitive, draw.Primitive.Skinned,
                _ctx.Materials.FacingOf(draw).DepthOnly, surface != 0 ? draw.Primitive.MaterialId : -1) with { Surface = surface }, reorder);
        }
        ref var encoder = ref pass.Encoder;
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        var activePipeline = default(PipelineHandle);
        foreach (var batch in _batches.Batches)
        {
            var geometry = batch.Geometry;
            var surface = geometry.Surface;
            var pipeline = surface != 0
                ? _ctx.Programs.GetSurfaceMotion(surface, instanced: true, geometry.SkinnedStream, geometry.Facing)
                : InstancedPipeline(geometry.SkinnedStream, geometry.Facing);
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                encoder.SetBindGroup(0, surface != 0 ? _instances.GroupFor(MaterialPrograms.SurfaceMotionInstancesGroup) : _instances.Group);
                BindFrame(ref encoder, surface);
                activePipeline = pipeline;
            }
            if (surface != 0) encoder.SetBindGroup(2, _ctx.Materials.GetBaseBindGroup(geometry.Cutout));
            var first = _instances.Count;
            for (var index = batch.First; index >= 0; index = _batches.Next(index))
                _instances.Staging[_instances.Count++] = Motion(bucket[index], objects, includeHistory, surface != 0);
            encoder.SetGeometry(geometry);
            encoder.DrawIndexed(new DrawIndexedCommand(geometry.IndexCount, (uint)batch.Count, 0, 0, (uint)first));
            DrawCalls++;
            SavedDrawCalls += batch.Count - 1;
        }
    }

    /// <summary>The surface shader whose own motion program draws the primitive, one that places its vertices; 0 where
    /// the stock program draws it.</summary>
    private int SurfaceOf(PbrPrimitive primitive) =>
        _ctx.Materials.Displaces(primitive.MaterialId) ? _ctx.Materials.GetProgramId(primitive.MaterialId) : 0;

    /// <summary>Group 1 for the pipeline just set: the palettes alone for the stock programs, the frame and the palettes
    /// for a surface shader's.</summary>
    private void BindFrame(ref RenderCommandEncoder encoder, int surface)
    {
        var group = _jointGroup;
        if (surface != 0)
        {
            _surfaceFrame ??= new FrameBinding(_ctx, "PbrMotionSurfaceFrame", _ctx.Programs.SurfaceMotionFrameGroup);
            group = _surfaceFrame.GroupWith(_previousJoints);
        }
        if (group == _boundFrame) return;
        encoder.SetBindGroup(1, group);
        _boundFrame = group;
    }

    private void RecordSurfaceDraw(ref RenderCommandEncoder encoder, in FrameDraw item, ReadOnlySpan<DrawUniformsGpu> objects,
        bool includeHistory)
    {
        var primitive = item.Primitive;
        var draw = Motion(item, objects, includeHistory, surface: true);
        var offset = _surfaceDrawCount++ * (int)_ctx.DrawStride;
        MemoryMarshal.Write(_surfaceDraws!.Staging.AsSpan(offset), in draw);
        encoder.SetBindGroup(0, _surfaceDraws.Group, dynamicOffset: (uint)offset);
        encoder.SetBindGroup(2, _ctx.Materials.GetBaseBindGroup(primitive.MaterialId));
        encoder.SetGeometry(primitive);
        encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
        DrawCalls++;
    }

    /// <summary>A draw's matrices, joint offsets and validity; an instance without history, or whose skinning
    /// changed since, moves with the camera alone and writes validity 0.</summary>
    /// <param name="surface">Whether a surface shader's vertex hook places it, which reads in the last word the seconds
    /// it placed the vertex at last frame.</param>
    private MotionDrawGpu Motion(in FrameDraw item, ReadOnlySpan<DrawUniformsGpu> objects, bool includeHistory, bool surface = false)
    {
        ref readonly var data = ref objects[item.ObjectIndex];
        var jointOffset = (int)data.Highlight.Y;
        var previous = default(MotionHistory.InstanceState);
        var valid = includeHistory && HistoryReady && _history.TryPrevious(item.Instance, out previous)
            && (jointOffset >= 0) == (previous.JointOffset >= 0);
        if (!valid) previous = new MotionHistory.InstanceState(data.Model, jointOffset);
        return new MotionDrawGpu
        {
            CurrentMvp = data.Mvp,
            PreviousMvp = valid ? previous.Model * _history.ViewProjection : data.Mvp,
            Params = new Vector4(jointOffset, previous.JointOffset, valid ? 1f : 0f,
                surface ? valid ? _historyTime : _ctx.Scene.ElapsedSeconds : 0f),
        };
    }

    private void EnsureInstancedProgram()
    {
        if (_instancedProgram is not null) return;
        _instancedProgram = _ctx.Shaders.Load(InstancedProgram);
        ShaderStruct.VerifyStorage<MotionDrawGpu>(_instancedProgram, "instances");
    }

    /// <summary>Checks a surface shader's motion program's draw records, single and instanced, against their mirror.</summary>
    internal static void ValidateSurfaceMotion(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<MotionDrawGpu>(program, "surfaceMotion");
        ShaderStruct.VerifyStorage<MotionDrawGpu>(program, "surfaceMotionDraws");
    }

    private PipelineHandle InstancedPipeline(bool skinned, Facing facing)
    {
        ref var pipeline = ref _instancedPipelines[PipelineVariants.Index(skinned, facing)];
        if (!pipeline.IsValid)
            pipeline = _ctx.Renderer.CreatePipeline(_instancedProgram!, TextureFormat.Rgba16Float,
                depthStencilFormat: TextureFormat.Depth32Float, depthWriteEnabled: true, depthCompare: PbrTargets.NearerDepth,
                vertexEntryPoint: skinned ? "vertexMainSkinned" : "vertexMain", cullMode: facing.Cull, frontFace: facing.FrontFace);
        return pipeline;
    }

    public void BeforeSubmit()
    {
        if (!_recorded) return;
        if (_drawCount > 0)
            _ctx.Renderer.UpdateBuffer<byte>(_drawRing!.Buffer, 0, _drawRing!.Staging.AsSpan(0, _drawCount * (int)_ctx.DrawStride));
        if (_surfaceDrawCount > 0)
            _ctx.Renderer.UpdateBuffer<byte>(_surfaceDraws!.Buffer, 0, _surfaceDraws.Staging.AsSpan(0, _surfaceDrawCount * (int)_ctx.DrawStride));
        _instances.Upload();
        UploadHistory();
        // Upload the old CPU snapshot before overwriting it. Copying JointBuffer at frame start
        // would copy the newly staged pose and erase all deformation velocity.
        if (_jointCount > 0)
            _ctx.Renderer.UpdateBuffer<Matrix4x4>(_previousJoints, 0, _jointSnapshot.AsSpan(0, _jointCount));
        // An inactive feature misses palette writes. Reset from the complete current state,
        // including identity slots that have never been explicitly staged, on every restart.
        // Otherwise only the prefix changed this frame needs uploading on the next frame. Read here:
        // the renderer clears the high-water mark once it uploads the palettes. Kept as a maximum so a
        // frame that is dropped still contributes the slots it changed to the next snapshot.
        _pendingJointCount = Math.Max(_pendingJointCount, HistoryReady ? _ctx.JointHighWater : _ctx.JointCapacity);
    }

    /// <summary>This frame becomes the previous one for motion only if the GPU drew it.</summary>
    public void EndFrame(bool submitted)
    {
        if (!_recorded || !submitted) return;
        _jointCount = Math.Min(_pendingJointCount, _jointSnapshot.Length);
        _pendingJointCount = 0;
        _ctx.JointPalettes.AsSpan(0, _jointCount).CopyTo(_jointSnapshot);
        _history.Capture(_ctx.Scene, _ctx.ViewProjection, _ctx.Opaque, _ctx.Frame.Objects);
        HistorySubmitted();
        _historyTime = _ctx.Scene.ElapsedSeconds;
    }

    private const string Program = "Shaders.motionVectors";
    private const string InstancedProgram = "Shaders.motionVectorsInstanced";
    private const string GpuProgram = "Shaders.motionVectorsGpu";

    /// <summary>Destroys the pipelines built from a replaced program, which rebuild from it on their next use, but for
    /// the one <see cref="EnsureResources"/> builds ahead of its use, which it builds again now.</summary>
    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        switch (name)
        {
            case Program when _program is not null:
                var laidOut = ShaderPrograms.WithDynamicDrawRing(program);
                var warmed = PipelineVariants.Index(skinned: false, default);
                EnginePrograms.Swap(_ctx.Renderer, ref _pipelines[warmed], CreatePipeline(laidOut, skinned: false, default));
                _program = laidOut;
                DestroyPipelines(_pipelines, keep: warmed);
                break;
            case InstancedProgram when _instancedProgram is not null:
                _instancedProgram = program;
                DestroyPipelines(_instancedPipelines);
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
        DestroyPipelines(_gpuPipelines);
        if (_gpuView.IsValid) _ctx.Renderer.DestroyBuffer(_gpuView);
        DestroyPipelines(_instancedPipelines);
        _instances.Dispose();
        _historyDraws.Dispose();
        _historyMaterials?.Dispose();
        if (_program is null) return;
        DestroyPipelines(_pipelines);
        _drawRing?.Dispose();
        _surfaceDraws?.Dispose();
        _surfaceFrame?.Dispose();
        if (_jointGroup.IsValid) _ctx.Renderer.DestroyBindGroup(_jointGroup);
        if (_previousJoints.IsValid) _ctx.Renderer.DestroyBuffer(_previousJoints);
    }
}

internal sealed class MotionHistory
{
    internal readonly record struct InstanceState(Matrix4x4 Model, int JointOffset);

    private readonly Dictionary<PbrInstance, InstanceState> _instances = new(ReferenceEqualityComparer.Instance);
    private PbrScene? _scene;
    private ulong _version;

    public Matrix4x4 ViewProjection { get; private set; }

    public bool Begin(PbrScene scene)
    {
        if (!ReferenceEquals(_scene, scene) || _version != scene.TemporalHistoryVersion)
        {
            Reset();
            return false;
        }
        return true;
    }

    public bool TryPrevious(PbrInstance instance, out InstanceState state) => _instances.TryGetValue(instance, out state);

    /// <summary>Keeps the frame's camera and every opaque draw's model and joint offset as the next frame's history.</summary>
    /// <remarks>Draws the camera culled are kept too, though the pass did not draw them, so a draw that enters the view
    /// reprojects as it would had it been drawn the frame before.</remarks>
    public void Capture(PbrScene scene, Matrix4x4 viewProjection,
        List<FrameDraw> opaque, List<DrawUniformsGpu> objects)
    {
        _scene = scene;
        _version = scene.TemporalHistoryVersion;
        ViewProjection = viewProjection;
        _instances.Clear();
        var captured = CollectionsMarshal.AsSpan(objects);
        foreach (var draw in opaque)
        {
            ref readonly var data = ref captured[draw.ObjectIndex];
            _instances[draw.Instance] = new InstanceState(data.Model, (int)data.Highlight.Y);
        }
    }

    /// <summary>Keeps one draw more, a blended one whose history follows it.</summary>
    public void Capture(in FrameDraw draw, List<DrawUniformsGpu> objects)
    {
        ref readonly var data = ref CollectionsMarshal.AsSpan(objects)[draw.ObjectIndex];
        _instances[draw.Instance] = new InstanceState(data.Model, (int)data.Highlight.Y);
    }

    public void Reset()
    {
        _scene = null;
        _instances.Clear();
    }
}
