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
        CountDraws(ref _pathReport, _pathReportStream, frame.GpuDriven,
            Pipeline.Find<OcclusionCullingFeature>()?.IndirectBuffer ?? default);
        _pathReportStream = default;
    }

    /// <summary>Adds every draw of the geometry passes in <paramref name="stream"/> to <paramref name="report"/>.</summary>
    /// <param name="gpuDriven">Whether the frame ran the GPU-driven path, whose frames have no CPU-path indirect draws:
    /// CPU-path occlusion culling stands down in them.</param>
    /// <param name="occlusionRecords">The buffer of CPU-path occlusion's per-draw records; its batches draw from another.</param>
    internal static void CountDraws(ref PbrPathReport report, in RenderCommandStream stream, bool gpuDriven, BufferHandle occlusionRecords)
    {
        var names = stream.PassNames;
        if (names is null) return;
        var passIndex = -1;
        PbrGeometryPass? pass = null;
        foreach (ref readonly var command in stream.Commands.Span)
        {
            var kind = command.Kind;
            if (kind is RenderCommandKind.BeginPass or RenderCommandKind.BeginComputePass or RenderCommandKind.HostPass)
            {
                passIndex++;
                pass = passIndex < names.Count ? GeometryPassOf(names[passIndex]) : null;
                continue;
            }
            if (pass is not { } geometry) continue;
            switch (kind)
            {
                case RenderCommandKind.DrawIndexed:
                    var draw = command.DrawIndexed;
                    report.AddDraw(geometry, draw.InstanceCount > 1 ? PbrDrawPath.CpuInstanced : PbrDrawPath.CpuPerDraw,
                        new PbrDrawCounts(1, 0, draw.InstanceCount, (long)(draw.IndexCount / 3) * draw.InstanceCount));
                    break;
                case RenderCommandKind.DrawIndexedIndirect:
                    var path = gpuDriven ? PbrDrawPath.GpuDriven
                        : command.DrawIndexedIndirect.Buffer == occlusionRecords ? PbrDrawPath.CpuPerDraw : PbrDrawPath.CpuInstanced;
                    report.AddDraw(geometry, path, new PbrDrawCounts(1, 1, 0, 0));
                    break;
                case RenderCommandKind.MultiDrawIndexedIndirect:
                case RenderCommandKind.MultiDrawIndexedIndirectCount:
                    report.AddDraw(geometry, PbrDrawPath.GpuDriven, new PbrDrawCounts(1, 1, 0, 0));
                    break;
            }
        }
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
