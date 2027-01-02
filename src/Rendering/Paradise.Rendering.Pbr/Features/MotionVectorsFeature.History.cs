using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>The surface history of a frame and of the one before it, published where there is one.</summary>
internal readonly record struct SurfaceHistoryFrameData(GraphTexture Current, GraphTexture Previous)
{
    public static FrameDataKey<SurfaceHistoryFrameData> Key { get; } = new("Pbr.SurfaceHistory.Frame");
}

// The surface history (Surface/surfaceHistory.slang): the materials that say something of their past, drawn once more over the depth
// the motion vectors left, into a target of their own. A frame that shows none has neither the pass nor the targets.
public sealed partial class MotionVectorsFeature
{
    private readonly DepthBatching _historyBatches = new();
    private readonly DepthInstanceBuffer<SurfaceHistoryDrawGpu> _historyDraws;
    private DrawRing? _historyMaterials;
    private int _historyMaterialCount;
    private int _historyIndex;
    private bool _historyDrawn;     // this frame has the pass
    private bool _historyKept;      // the last submitted frame had it, and left the other target
    private bool _historyShown;     // this frame shows a material that says something

    /// <summary>Whether the last frame had a surface history: a visible material that says something of its past (<see cref="PbrHistory"/>),
    /// or the frame before did.</summary>
    public bool SurfaceHistoryDrawn => _historyDrawn;

    /// <summary>Whether a blended draw leaves the motion of what is behind it.</summary>
    private bool KeepsBehind(in FrameDraw draw) => _ctx.Materials.HasHistories && _ctx.Materials.HistoryOf(draw.Primitive.MaterialId) is not null;

    private bool ShowsHistory()
    {
        var materials = _ctx.Materials;
        if (!materials.HasHistories) return false;
        for (var i = 0; i < _ctx.Opaque.Count; i++)
            if (Visible(_visibility.Opaque.Span, i) && materials.HistoryOf(_ctx.Opaque[i].Primitive.MaterialId) is not null) return true;
        for (var i = 0; i < _ctx.Blend.Count; i++)
            if (Visible(_visibility.Blend.Span, i) && materials.HistoryOf(_ctx.Blend[i].Primitive.MaterialId) is not null) return true;
        if (!_gpu.Active) return false;
        foreach (ref readonly var group in _gpu.Groups.Span)
            if (materials.HistoryOf(group.Primitive.MaterialId) is not null) return true;
        return false;
    }

    private void DeclareHistory(in FrameContext frame)
    {
        _historyMaterialCount = 0;
        _historyDraws.Count = 0;
        _historyShown = ShowsHistory();
        // One frame more after the last one that showed any, or what it left behind would stay unseen.
        _historyDrawn = _historyShown || (_historyKept && HistoryReady);
        if (!_historyDrawn)
        {
            _historyKept = false;
            if (!_ctx.Materials.HasHistories) ReleaseHistoryTargets();
            return;
        }
        var graph = frame.Graph;
        foreach (var name in PbrTargets.SurfaceHistory) _ctx.Targets.Ensure(name, _ctx.RenderSizeTarget(TextureFormat.Rgba16Float));
        var (current, previous) = (graph.Texture(PbrTargets.SurfaceHistory[_historyIndex]), graph.Texture(PbrTargets.SurfaceHistory[1 - _historyIndex]));
        if (!_historyKept || !HistoryReady)
            graph.AddRasterPass("MotionVectors.NoHistory", RenderPassEvent.AfterPrepass, offset: 1)
                .Color(0, previous, LoadOp.Clear, clear: default)
                .Record(this, static (MotionVectorsFeature _, ref PassRecording _, int _) => { });
        var pass = graph.AddRasterPass("MotionVectors.History", RenderPassEvent.AfterPrepass, offset: 1)
            // The next frame reads it, whether or not anything does now.
            .NeverCull()
            .Color(0, current, LoadOp.Clear, clear: default)
            .Depth(graph.Texture(PbrTargets.MotionDepth), LoadOp.Load);
        if (_historyShown && _gpu.Active)
            pass.Reads(_gpu.Arguments)
                .BindGroup(0, "PbrGpuSurfaceHistory", MaterialPrograms.SurfaceHistoryGpuGroup,
                [
                    GraphBinding.TrackedBuffer(6, _gpu.Draws, 0, _gpu.DrawBytes),
                    GraphBinding.TrackedBuffer(7, _gpu.Visible, 0, _gpu.VisibleBytes),
                    GraphBinding.Buffer(8, _gpu.PreviousModelBuffer, 0, _gpu.PreviousModelBytes),
                    GraphBinding.Buffer(9, _gpu.InstanceBuffer, 0, _gpu.InstanceBytes),
                ]);
        pass.Record(this, RecordHistory);
        frame.Blackboard.Publish(PbrResults.SurfaceHistory, current);
        frame.Blackboard.Publish(SurfaceHistoryFrameData.Key, new SurfaceHistoryFrameData(current, previous));
    }

    private static void RecordHistory(MotionVectorsFeature self, ref PassRecording pass, int _)
    {
        if (!self._historyShown) return;
        self._historyMaterials ??= new DrawRing(self._ctx.Renderer, "PbrSurfaceHistoryMaterials", MaterialPrograms.SurfaceHistoryMaterialGroup,
            (uint)Unsafe.SizeOf<SurfaceHistoryMaterialGpu>());
        self._historyMaterials.EnsureCapacity(self._ctx.Frame.DrawCount + (self._gpu.Active ? self._gpu.GroupCount : 0));
        self._historyDraws.EnsureCapacity(Math.Max(self._ctx.Frame.DrawCount, 1), null);
        self._surfaceFrame ??= new FrameBinding(self._ctx, "PbrMotionSurfaceFrame", self._ctx.Programs.SurfaceMotionFrameGroup);
        pass.Encoder.SetBindGroup(1, self._surfaceFrame.GroupWith(self._previousJoints));
        self.RecordHistoryBucket(ref pass, self._ctx.Opaque, self._visibility.Opaque.Span, followed: false);
        self.RecordHistoryGroups(ref pass);
        // What a blended surface adds goes over the surfaces whose history is followed, whichever is drawn first in the main pass.
        self.RecordHistoryBucket(ref pass, self._ctx.Blend, self._visibility.Blend.Span, followed: true);
        self.RecordHistoryBucket(ref pass, self._ctx.Blend, self._visibility.Blend.Span, followed: false);
    }

    private void RecordHistoryBucket(ref PassRecording pass, List<FrameDraw> bucket, ReadOnlySpan<bool> visible, bool followed)
    {
        var materials = _ctx.Materials;
        _historyBatches.Clear(bucket.Count);
        for (var i = 0; i < bucket.Count; i++)
        {
            if (!Visible(visible, i)) continue;
            var draw = bucket[i];
            var material = draw.Primitive.MaterialId;
            if (materials.HistoryOf(material) is not { } history || (history.Blend && history.Follows) != followed) continue;
            _historyBatches.Add(i, DepthGeometry.From(draw.Primitive, draw.Primitive.Skinned, materials.FacingOf(draw), material), reorder: true);
        }
        if (_historyBatches.Batches.Count == 0) return;
        ref var encoder = ref pass.Encoder;
        encoder.SetBindGroup(0, _historyDraws.GroupFor(MaterialPrograms.SurfaceHistoryInstancesGroup));
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        foreach (var batch in _historyBatches.Batches)
        {
            var geometry = batch.Geometry;
            var history = materials.HistoryOf(geometry.Cutout)!;
            BindHistory(ref encoder, geometry.Cutout, history, gpu: false, geometry.SkinnedStream, geometry.Facing);
            var first = _historyDraws.Count;
            for (var index = batch.First; index >= 0; index = _historyBatches.Next(index))
            {
                var motion = Motion(bucket[index], objects, includeHistory: history.Follows, surface: true);
                _historyDraws.Staging[_historyDraws.Count++] = new SurfaceHistoryDrawGpu
                {
                    Instance = objects[bucket[index].ObjectIndex],
                    PreviousMvp = motion.PreviousMvp,
                    Params = motion.Params,
                };
            }
            encoder.SetGeometry(geometry);
            encoder.DrawIndexed(new DrawIndexedCommand(geometry.IndexCount, (uint)batch.Count, 0, 0, (uint)first));
        }
    }

    private void RecordHistoryGroups(ref PassRecording pass)
    {
        if (!_gpu.Active) return;
        ref var encoder = ref pass.Encoder;
        var bound = false;
        var groups = _gpu.Groups.Span;
        for (var i = 0; i < groups.Length; i++)
        {
            ref readonly var group = ref groups[i];
            if (_ctx.Materials.HistoryOf(group.Primitive.MaterialId) is not { } history) continue;
            if (!bound) encoder.SetBindGroup(0, pass.BindGroup(0));
            bound = true;
            BindHistory(ref encoder, group.Primitive.MaterialId, history, gpu: true, skinned: false, group.Facing);
            encoder.SetGeometry(group);
            encoder.DrawIndexedIndirect(_gpu.Command(GpuDrivenFrameData.CameraView, i));
        }
    }

    /// <summary>The pipeline of a material's surface history, its group and what it says.</summary>
    private void BindHistory(ref RenderCommandEncoder encoder, int material, MaterialHistory history, bool gpu, bool skinned, Facing facing)
    {
        var program = _ctx.Programs.HistoryProgramOf(_ctx.Materials.GetProgramId(material));
        encoder.SetPipeline(_ctx.Programs.GetHistory(program, gpu, skinned, facing,
            covered: _ctx.Materials.IsCutout(material) || history.Reactivity < 0f, behind: !history.Follows, followed: history.Blend && history.Follows));
        encoder.SetBindGroup(2, _ctx.Materials.GetHistoryBindGroup(material, stock: program == 0));
        var says = new SurfaceHistoryMaterialGpu
        {
            PreviousViewProj = _history.ViewProjection,
            TexcoordMotion = history.TexcoordMotion,
            Reactivity = history.Reactivity,
            PreviousSeconds = HistoryReady ? _historyTime : _ctx.Scene.ElapsedSeconds,
            Follows = history.Follows ? 1u : 0u,
            GpuFrame = _gpu.Frame,
            GpuHistoryReady = HistoryReady ? 1u : 0u,
        };
        var offset = _historyMaterialCount++ * (int)_ctx.DrawStride;
        MemoryMarshal.Write(_historyMaterials!.Staging.AsSpan(offset), in says);
        encoder.SetBindGroup(3, _historyMaterials.Group, dynamicOffset: (uint)offset);
    }

    private void UploadHistory()
    {
        if (!_historyDrawn || _historyMaterialCount == 0) return;
        _ctx.Renderer.UpdateBuffer<byte>(_historyMaterials!.Buffer, 0, _historyMaterials.Staging.AsSpan(0, _historyMaterialCount * (int)_ctx.DrawStride));
        _historyDraws.Upload();
    }

    private void HistorySubmitted()
    {
        _historyKept = _historyShown;
        if (_historyDrawn) _historyIndex = 1 - _historyIndex;
        if (!_historyShown) return;
        foreach (var draw in _ctx.Blend)
            if (_ctx.Materials.HistoryOf(draw.Primitive.MaterialId) is { Follows: true }) _history.Capture(draw, _ctx.Frame.Objects);
    }

    private void ReleaseHistoryTargets()
    {
        foreach (var name in PbrTargets.SurfaceHistory) _ctx.Targets.Release(name);
    }
}
