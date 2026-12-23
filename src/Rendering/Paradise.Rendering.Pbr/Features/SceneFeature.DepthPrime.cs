using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Depth priming: the opaque bucket's depth, drawn in a depth-only pass before the main
/// pass shades anything.</summary>
/// <remarks>Without it an immediate-mode GPU shades every opaque layer a pixel's draws cover until
/// the nearest one is drawn. With it a shading fragment behind the nearest opaque surface fails
/// the depth test before it is shaded, so each visible opaque pixel is shaded once. The primed
/// depth sits slightly behind the surface (Shaders/Common/depthPrime.slang), so the shading
/// draws' own Greater test against what they write still decides every pixel, equal-depth ties
/// included: the image is the one an unprimed pass draws.</remarks>
public sealed partial class SceneFeature
{
    /// <summary>Declares the priming pass ahead of the main pass; false where nothing is primed.</summary>
    /// <remarks>GPU-driven occlusion primes in two phases, whatever <see cref="PbrVisibility.DepthPrimingEnabled"/>
    /// says: the first draws what was visible last frame, and its depth is what the depth pyramid
    /// is built from; the second, after the pyramid's cull, draws what the first did not.</remarks>
    private bool DeclareDepthPrime(FrameGraph graph, GraphTexture depth, GraphTexture shadows)
    {
        var occlusion = _gpu.Occlusion;
        if (!(_ctx.Scene.Visibility.DepthPrimingEnabled || occlusion) || (_ctx.Opaque.Count == 0 && !_gpu.Active)) return false;
        var prime = graph.AddRasterPass("Main.DepthPrime", RenderPassEvent.Opaque,
                occlusion ? GpuDrivenFrameData.FirstPhaseOffset : -1)
            .Depth(depth, LoadOp.Clear, clear: PbrTargets.FarDepth);
        DeclareCulledReads(prime);
        // Group 1 carries the joint palette skinned transforms read.
        DeclareFrameGroup(prime, shadows);
        prime.Record(this, RecordDepthPrime);
        if (!occlusion) return true;
        var late = graph.AddRasterPass("Main.DepthPrime.Late", RenderPassEvent.Opaque, GpuDrivenFrameData.SecondPhaseOffset)
            .Depth(depth, LoadOp.Load, clear: PbrTargets.FarDepth);
        DeclareCulledReads(late);
        DeclareFrameGroup(late, shadows);
        late.Record(this, RecordLateDepthPrime);
        return true;
    }

    private static void RecordDepthPrime(SceneFeature self, ref PassRecording pass, int _)
    {
        self.EncodeDepthPrime(ref pass);
        self.EncodeGpuGroups(ref pass, prime: true,
            self._gpu.Occlusion ? GpuDrivenFrameData.FirstPhaseView : GpuDrivenFrameData.CameraView);
    }

    private static void RecordLateDepthPrime(SceneFeature self, ref PassRecording pass, int _) =>
        self.EncodeGpuGroups(ref pass, prime: true, GpuDrivenFrameData.SecondPhaseView);

    /// <summary>The opaque bucket's occluders, batched and drawn exactly as the main pass draws
    /// them, through the stock transform.</summary>
    /// <remarks>A custom program is primed only when it promises the stock geometry and coverage
    /// (<see cref="MaterialProgramOptions.OpaqueCoverage"/>); a displaced or discarding one is left
    /// to its own draw. A surface shader that displaces an opaque material primes through its own
    /// transform, which binds the material its vertex hook may read.</remarks>
    private void EncodeDepthPrime(ref PassRecording pass)
    {
        var ctx = _ctx;
        var opaque = ctx.Opaque;
        var materials = ctx.Materials;
        ref var encoder = ref pass.Encoder;
        pass.SetBindGroup(1);
        var activePipeline = default(PipelineHandle);
        for (var first = 0; first < opaque.Count;)
        {
            var draw = opaque[first];
            var primitive = draw.Primitive;
            var visible = _frustum.OpaqueVisible(first);
            var count = OpaqueBatchCount(first, visible);
            var slot = first;
            first += count;
            var material = primitive.MaterialId;
            var surface = materials.Displaces(material) && !materials.IsCutout(material) ? materials.GetProgramId(material) : 0;
            if (!visible || (surface == 0 && !materials.IsOccluder(material))) continue;

            var pipeline = surface != 0
                ? ctx.Programs.GetSurfaceDepthPrime(surface, count > 1, primitive.Skinned, materials.FacingOf(draw))
                : ctx.Programs.GetDepthPrime(count > 1, primitive.Skinned, materials.FacingOf(draw));
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            if (surface != 0) encoder.SetBindGroup(2, materials.GetDepthBindGroup(material));
            if (count > 1) encoder.SetBindGroup(0, _instancing.GroupFor(opaque: true));
            else encoder.SetBindGroup(0, ctx.DrawGroup, dynamicOffset: (uint)(slot * ctx.DrawStride));
            encoder.SetGeometry(primitive);
            if (_occlusion.Active)
                encoder.DrawIndexedIndirect(CulledDraw(slot, count));
            else
                encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount,
                    count > 1 ? (uint)_instancing.Batch(opaque: true, slot).Instances : 1u, 0, 0, count > 1 ? (uint)slot : 0));
        }
    }
}
