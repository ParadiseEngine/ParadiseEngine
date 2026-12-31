using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

public sealed partial class PbrRenderer
{
    private PbrPathReport _pathReport;
    private RenderCommandStream _pathReportStream;
    private bool _pathReportPending;

    private void BeginPathReport()
    {
        _pathReport = default;
        _pathReportStream = default;
        _pathReportPending = false;
    }

    /// <summary>Keeps the frame's commands for <see cref="LastPathReport"/>, which counts them only if a host reads it.</summary>
    /// <remarks>They stay valid until the next frame resets the command writer, which <see cref="BeginPathReport"/> precedes.</remarks>
    private void EndPathReport(in RenderCommandStream stream)
    {
        _pathReportStream = stream;
        _pathReportPending = true;
    }

    private void CompletePathReport()
    {
        _pathReportPending = false;
        var frame = _ctx.Frame;
        _pathReport.GpuDriven = frame.GpuDriven;
        for (var reason = 0; reason < PbrPathReport.ReasonCount; reason++)
            _pathReport.SetContent((PbrPathReason)reason, frame.Content((PbrPathReason)reason));
        for (var pass = 0; pass < PbrPathReport.PassCount; pass++)
            _pathReport.SetRuns((PbrGeometryPass)pass, frame.GpuRuns.Of((PbrGeometryPass)pass));
        // As the groups the frame drew formed; they form again before a frame draws them otherwise.
        if (frame.GpuDriven && Pipeline.Find<GpuDrivenFeature>() is { Active: true } gpuDriven)
            for (var reason = 0; reason < PbrPathReport.RecordReasonCount; reason++)
                _pathReport.SetRecords((PbrRecordReason)reason, gpuDriven.Scene.RecordCounts((PbrRecordReason)reason));
        var culled = Pipeline.IsEnabled(PbrFeatures.Shadows.Id) && Pipeline.Find<ShadowFeature>() is { } shadows ? shadows.CulledCounts : default;
        if (Pipeline.Find<FrustumCullingFeature>() is { } camera)
        {
            culled.Add(PbrCullView.Camera, PbrCullReason.Frustum, camera.CulledDrawCount);
            culled.Add(PbrCullView.Camera, PbrCullReason.Size, camera.SmallDrawCount);
        }
        _pathReport.Culled = culled;
        CountDraws(ref _pathReport, _pathReportStream, frame.GpuDriven,
            Pipeline.Find<OcclusionCullingFeature>()?.IndirectBuffer ?? default);
        _pathReportStream = default;
    }

    /// <summary>Reads back what the last frame's culling on the GPU left out: GPU-driven instances, where
    /// <see cref="GpuDrivenFeature.CountCulled"/> was set for the frame, and the CPU path's draws that occlusion hid.</summary>
    /// <remarks>Waits for the GPU, so it is for tools and tests. False where the backend cannot read back, or a GPU-driven frame
    /// did not count.</remarks>
    public bool TryReadGpuCulled(out PbrCullCounts counts)
    {
        counts = default;
        if (_renderer is not IReadbackRenderer backend || _rendering) return false;
        if (Pipeline.Find<GpuDrivenFeature>() is { Active: true } gpuDriven)
        {
            if (!gpuDriven.CountedCulled) return false;
            var camera = ReadWords(backend, gpuDriven.ArgumentBuffer, gpuDriven.CulledCountOffset, 3);
            for (var reason = 0; reason < camera.Length; reason++) counts.Add(PbrCullView.Camera, (PbrCullReason)reason, (int)camera[reason]);
            if (Pipeline.Find<ShadowFeature>() is { Views.Count: > 0 } shadows && shadows.GpuCasters.CulledCountOffset is > 0 and var offset)
            {
                var casters = ReadWords(backend, shadows.GpuArgumentBuffer, offset, 4);
                for (var i = 0; i < casters.Length; i++)
                    counts.Add(i < 2 ? PbrCullView.Cascades : PbrCullView.LocalShadows, (PbrCullReason)(i % 2), (int)casters[i]);
            }
        }
        if (Pipeline.Find<OcclusionCullingFeature>() is { Active: true } occlusion)
        {
            var records = ReadWords(backend, occlusion.IndirectBuffer, 0, occlusion.DrawCount * 5);
            for (var draw = 0; draw < occlusion.DrawCount; draw++)
                if (occlusion.Bounds[draw].Visible != 0 && records[draw * 5 + 1] == 0) counts.Add(PbrCullView.Camera, PbrCullReason.Occlusion, 1);
        }
        return true;
    }

    private static ReadOnlySpan<uint> ReadWords(IReadbackRenderer backend, BufferHandle buffer, ulong offset, int count) =>
        MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(buffer, offset, (ulong)count * sizeof(uint)));

    /// <summary>Adds every draw and pipeline bind of the geometry passes in <paramref name="stream"/> to <paramref name="report"/>.</summary>
    /// <param name="gpuDriven">Whether the frame ran the GPU-driven path, whose frames have no CPU-path indirect draws:
    /// CPU-path occlusion culling stands down in them.</param>
    /// <param name="occlusionRecords">The buffer of CPU-path occlusion's per-draw records; its batches draw from another.</param>
    internal static void CountDraws(ref PbrPathReport report, in RenderCommandStream stream, bool gpuDriven, BufferHandle occlusionRecords)
    {
        var names = stream.PassNames;
        if (names is null) return;
        var passIndex = -1;
        PbrGeometryPass? pass = null;
        var boundUnused = false;
        foreach (ref readonly var command in stream.Commands.Span)
        {
            var kind = command.Kind;
            if (kind is RenderCommandKind.BeginPass or RenderCommandKind.BeginComputePass or RenderCommandKind.HostPass)
            {
                if (boundUnused && pass is { } ended) report.AddPipelines(ended, new PbrPipelineCounts(0, 1));
                boundUnused = false;
                passIndex++;
                pass = passIndex < names.Count ? GeometryPassOf(names[passIndex]) : null;
                continue;
            }
            if (pass is not { } geometry) continue;
            switch (kind)
            {
                case RenderCommandKind.SetPipeline:
                    report.AddPipelines(geometry, new PbrPipelineCounts(1, boundUnused ? 1 : 0));
                    boundUnused = true;
                    break;
                case RenderCommandKind.Draw:
                case RenderCommandKind.DrawMeshTasks:
                    boundUnused = false;
                    break;
                case RenderCommandKind.DrawIndexed:
                    boundUnused = false;
                    var draw = command.DrawIndexed;
                    report.AddDraw(geometry, draw.InstanceCount > 1 ? PbrDrawPath.CpuInstanced : PbrDrawPath.CpuPerDraw,
                        new PbrDrawCounts(1, 0, draw.InstanceCount, (long)(draw.IndexCount / 3) * draw.InstanceCount));
                    break;
                case RenderCommandKind.DrawIndexedIndirect:
                    boundUnused = false;
                    var path = gpuDriven ? PbrDrawPath.GpuDriven
                        : command.DrawIndexedIndirect.Buffer == occlusionRecords ? PbrDrawPath.CpuPerDraw : PbrDrawPath.CpuInstanced;
                    report.AddDraw(geometry, path, new PbrDrawCounts(1, 1, 0, 0));
                    break;
                case RenderCommandKind.MultiDrawIndexedIndirect:
                case RenderCommandKind.MultiDrawIndexedIndirectCount:
                    boundUnused = false;
                    report.AddDraw(geometry, PbrDrawPath.GpuDriven, new PbrDrawCounts(1, 1, 0, 0));
                    break;
            }
        }
        if (boundUnused && pass is { } last) report.AddPipelines(last, new PbrPipelineCounts(0, 1));
    }

    /// <summary>The geometry pass a frame graph pass belongs to, by the name its feature gives it; null for any other.</summary>
    internal static PbrGeometryPass? GeometryPassOf(string name) =>
        name.StartsWith("Main.DepthPrime", StringComparison.Ordinal) ? PbrGeometryPass.DepthPrime
        : name == "Main" || name.StartsWith("Main.", StringComparison.Ordinal) ? PbrGeometryPass.Main
        : name.StartsWith("Prepass.", StringComparison.Ordinal) ? PbrGeometryPass.Prepass
        : name.StartsWith("Shadow.", StringComparison.Ordinal) ? PbrGeometryPass.Shadows
        : name.StartsWith("MotionVectors.", StringComparison.Ordinal) ? PbrGeometryPass.MotionVectors
        : name == "Visibility.OccluderDepth" ? PbrGeometryPass.OccluderDepth
        : null;
}
