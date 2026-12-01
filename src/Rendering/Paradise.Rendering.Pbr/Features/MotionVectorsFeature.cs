using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Rasterizes camera, object and skinned motion for the opaque scene.</summary>
/// <remarks>XY is current UV minus previous UV, with a top-left origin and projection jitter
/// included. A temporal consumer samples at current UV minus XY, compares its saved depth with
/// Z (previous device depth), and rejects W = 0. Background and transparent geometry have no
/// history. Blended geometry conservatively rejects history over its full visible triangles.
/// CPU-deformed vertices and custom vertex displacement need their own motion pass.</remarks>
public sealed class MotionVectorsFeature : IRenderFeature
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MotionDrawGpu
    {
        public Matrix4x4 CurrentMvp;
        public Matrix4x4 PreviousMvp;
        public Vector4 Params;
    }

    [StructLayout(LayoutKind.Sequential, Size = 80)]
    private struct MotionViewGpu
    {
        public Matrix4x4 PreviousViewProj;
        public uint Frame;
        public uint HistoryReady;
    }

    private readonly PbrContext _ctx;
    private readonly MotionHistory _history = new();
    private ShaderProgramDesc? _gpuProgram;
    // Indexed by PipelineVariants.FacingIndex, for the GPU-driven groups.
    private readonly PipelineHandle[] _gpuPipelines = new PipelineHandle[PipelineVariants.Facings];
    private BufferHandle _gpuView;
    private GpuDrivenFrameData _gpu;
    private ShaderProgramDesc? _program;
    // Indexed by PipelineVariants.Index(skinned, facing): motion is written for the faces the scene shows.
    private readonly PipelineHandle[] _pipelines = new PipelineHandle[PipelineVariants.Count];
    private DrawRing? _drawRing;
    private BufferHandle _previousJoints;
    private BindGroupHandle _jointGroup;
    private Matrix4x4[] _jointSnapshot = [];
    private int _jointCount;
    private int _pendingJointCount;
    private int _jointGeneration = -1;
    private int _drawCount;
    private bool _recorded;

    internal MotionVectorsFeature(PbrContext ctx) => _ctx = ctx;

    public FeatureDefinition Definition => PbrFeatures.MotionVectors;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether this frame can reproject into the preceding rendered frame.</summary>
    public bool HistoryReady { get; private set; }

    /// <summary>The current motion target, or an invalid handle while motion is disabled.</summary>
    public TextureViewHandle View { get; private set; }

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
        _drawCount = 0;
        if (!_ctx.Scene.MotionVectors.Enabled && (frame.Requirements & FrameRequirements.MotionVectors) == 0)
        {
            ResetHistory();
            View = default;
            return;
        }

        EnsureResources();
        if (_jointGeneration != _ctx.JointGeneration) RebuildJoints();
        _drawRing!.EnsureCapacity(_ctx.DrawCapacity);
        _ctx.Targets.Ensure(PbrTargets.MotionVectors, _ctx.FrameTarget(TextureFormat.Rgba16Float));
        _ctx.Targets.Ensure(PbrTargets.MotionDepth, _ctx.FrameTarget(TextureFormat.Depth32Float));
        // View is public, so its producer and store must survive even without an in-graph consumer.
        _ctx.Targets.Export(PbrTargets.MotionVectors);
        View = _ctx.Targets.View(PbrTargets.MotionVectors);
        HistoryReady = _history.Begin(_ctx.Scene);
        var output = frame.Graph.Texture(PbrTargets.MotionVectors);
        var pass = frame.Graph.AddRasterPass("MotionVectors.Geometry", RenderPassEvent.AfterPrepass, offset: 1)
            .Color(0, output, LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 0f))
            .Depth(frame.Graph.Texture(PbrTargets.MotionDepth), LoadOp.Clear, clear: PbrTargets.FarDepth);
        _gpu = frame.Blackboard.GetOrDefault(GpuDrivenFrameData.Key, default);
        if (_gpu.Active) DeclareGpuGroup(pass);
        pass.Record(this, Record);
        frame.Blackboard.Publish(PbrResults.MotionVectors, output);
    }

    /// <summary>Group 0 of the GPU-driven motion program, over this frame's instance store and camera view.</summary>
    private void DeclareGpuGroup(FrameGraph.PassBuilder pass)
    {
        if (_gpuProgram is null)
        {
            _gpuProgram = ShaderPrograms.Load("Shaders.motionVectorsGpu");
            var view = default(MotionViewGpu);
            ShaderMirror.Uniform(_gpuProgram, "motionView", ref view)
                .Field("previousViewProj", ref view.PreviousViewProj)
                .Field("frame", ref view.Frame, trailingPadding: 12)
                .End();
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
        var gpu = self._gpu;
        if (!gpu.Active) return;
        ref var encoder = ref pass.Encoder;
        encoder.SetBindGroup(0, pass.BindGroup(0));
        var activePipeline = default(PipelineHandle);
        var groups = gpu.Groups.Span;
        for (var first = 0; first < groups.Length;)
        {
            var group = groups[first];
            var pipeline = self.GpuPipeline(group.Facing);
            var end = first + 1;
            while (end < groups.Length && self.GpuPipeline(groups[end].Facing) == pipeline && GpuDrivenFrameData.SameGeometry(groups[end], group)) end++;
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            encoder.SetGeometry(group);
            gpu.Draw(ref encoder, GpuDrivenFrameData.CameraView, first, end - first);
            first = end;
        }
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

    private void EnsureResources()
    {
        if (_program is not null) return;
        var renderer = _ctx.Renderer;
        _program = ShaderPrograms.WithDynamicDrawRing(ShaderPrograms.Load("Shaders.motionVectors"));
        var draw = default(MotionDrawGpu);
        ShaderMirror.Uniform(_program, "motion", ref draw)
            .Field("currentMvp", ref draw.CurrentMvp)
            .Field("previousMvp", ref draw.PreviousMvp)
            .Field("params", ref draw.Params)
            .End();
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

    private PipelineHandle CreatePipeline(bool skinned, Facing facing) => _ctx.Renderer.CreatePipeline(
        _program!, TextureFormat.Rgba16Float, depthStencilFormat: TextureFormat.Depth32Float,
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
        pass.Encoder.SetBindGroup(1, self._jointGroup);
        RecordBucket(self, ref pass, self._ctx.Opaque, includeHistory: true);
        RecordGpuGroups(self, ref pass);
        RecordBucket(self, ref pass, self._ctx.Blend, includeHistory: false);
    }

    private static void RecordBucket(MotionVectorsFeature self, ref PassRecording pass,
        List<FrameDraw> bucket, bool includeHistory)
    {
        var ctx = self._ctx;
        ref var encoder = ref pass.Encoder;
        var activePipeline = default(PipelineHandle);
        var objects = CollectionsMarshal.AsSpan(ctx.Frame.Objects);
        foreach (var item in bucket)
        {
            var instance = item.Instance;
            var primitive = item.Primitive;
            ref readonly var data = ref objects[item.ObjectIndex];
            var jointOffset = (int)data.Highlight.Y;
            var pipeline = self.Pipeline(primitive.Skinned, ctx.Materials.FacingOf(item));
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }

            var previous = default(MotionHistory.InstanceState);
            var valid = includeHistory && self.HistoryReady && self._history.TryPrevious(instance, out previous)
                && (jointOffset >= 0) == (previous.JointOffset >= 0);
            if (!valid) previous = new MotionHistory.InstanceState(data.Model, jointOffset);
            var draw = new MotionDrawGpu
            {
                CurrentMvp = data.Mvp,
                PreviousMvp = valid ? previous.Model * self._history.ViewProjection : data.Mvp,
                Params = new Vector4(jointOffset, previous.JointOffset, valid ? 1f : 0f, 0f),
            };
            var offset = self._drawCount++ * (int)ctx.DrawStride;
            MemoryMarshal.Write(self._drawRing!.Staging.AsSpan(offset), in draw);
            encoder.SetBindGroup(0, self._drawRing!.Group, dynamicOffset: (uint)offset);
            encoder.SetGeometry(primitive);
            encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
        }
    }

    public void BeforeSubmit()
    {
        if (!_recorded) return;
        if (_drawCount > 0)
            _ctx.Renderer.UpdateBuffer<byte>(_drawRing!.Buffer, 0, _drawRing!.Staging.AsSpan(0, _drawCount * (int)_ctx.DrawStride));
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
    }

    public void Dispose()
    {
        foreach (var pipeline in _gpuPipelines)
            if (pipeline.IsValid) _ctx.Renderer.DestroyPipeline(pipeline);
        if (_gpuView.IsValid) _ctx.Renderer.DestroyBuffer(_gpuView);
        if (_program is null) return;
        foreach (var pipeline in _pipelines)
            if (pipeline.IsValid) _ctx.Renderer.DestroyPipeline(pipeline);
        _drawRing?.Dispose();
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

    public void Reset()
    {
        _scene = null;
        _instances.Clear();
    }
}
