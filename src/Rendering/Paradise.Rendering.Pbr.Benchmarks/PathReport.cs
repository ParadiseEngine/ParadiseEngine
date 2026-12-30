using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary><c>--report true</c>: <see cref="PbrRenderer.LastPathReport"/> of each row's last frame, printed under the row (#524).</summary>
/// <remarks>The counts follow the scene and the backend's capabilities, not its speed: multi-draw pools geometry, which
/// changes where runs break.</remarks>
internal static class PathReport
{
    private static (PbrPathReport Report, double ReadMs, PbrCullCounts? OnGpu)? s_pending;

    /// <summary>Keeps the last frame's report for <see cref="PrintPending"/>, if the options ask for it, and how long the
    /// first read took: the draws are counted then.</summary>
    public static void Capture(Options options, PbrRenderer pbr)
    {
        if (!options.Report) return;
        var started = Stopwatch.GetTimestamp();
        var report = pbr.LastPathReport;
        var readMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        s_pending = (report, readMs, pbr.TryReadGpuCulled(out var onGpu) ? onGpu : null);
    }

    public static void PrintPending()
    {
        if (s_pending is not { } pending) return;
        s_pending = null;
        var (report, readMs, onGpu) = pending;
        foreach (var line in Lines(report, readMs)) Console.WriteLine($"  {line}");
        Console.WriteLine($"  Draws culled on the CPU: {Culled(report.Culled)}.");
        if (onGpu is { } counts) Console.WriteLine($"  Draws culled on the GPU: {Culled(counts)}.");
    }

    public static IEnumerable<string> Lines(PbrPathReport report, double readMs)
    {
        var drawn = report.Content(PbrPathReason.None);
        var off = report.OffPath;
        var ran = report.GpuDriven ? "" : "; the frame did not run the path";
        yield return Invariant(
            $"Path report, read in {readMs:0.000} ms: {report.Instances} instances, {drawn.Instances} GPU-driven ({drawn.Triangles} triangles at level 0), {off.Instances} off the path ({off.Triangles} triangles at their levels){ran}.");
        var reasons = Enum.GetValues<PbrPathReason>()
            .Where(reason => reason != PbrPathReason.None && report.Content(reason).Instances > 0)
            .OrderByDescending(reason => report.Content(reason).Triangles)
            .ThenByDescending(reason => report.Content(reason).Instances)
            .Select(reason =>
            {
                var content = report.Content(reason);
                return Invariant($"{reason} {content.Instances} instances, {content.Primitives} primitives, {content.Triangles} triangles");
            })
            .ToArray();
        if (reasons.Length > 0) yield return $"Off the path, by reason: {string.Join("; ", reasons)}.";
        var materials = Enum.GetValues<PbrRecordReason>()
            .Where(reason => report.Records(reason).Groups > 0)
            .Select(reason =>
            {
                var counts = report.Records(reason);
                var how = reason == PbrRecordReason.None ? "read from records" : $"bind groups ({reason})";
                return Invariant($"{counts.Materials} in {counts.Groups} groups {how}");
            })
            .ToArray();
        if (materials.Length > 0) yield return $"Materials of the GPU-driven groups: {string.Join("; ", materials)}.";
        foreach (var pass in Enum.GetValues<PbrGeometryPass>())
        {
            if (report.Draws(pass).Calls == 0) continue;
            var line = new StringBuilder(Invariant($"{pass}:"));
            foreach (var path in Enum.GetValues<PbrDrawPath>())
            {
                var draws = report.Draws(pass, path);
                if (draws.Calls == 0) continue;
                line.Append(Invariant($" {path} {draws.Calls} calls"));
                if (draws.IndirectCalls < draws.Calls)
                    line.Append(Invariant($", {draws.Instances} instances, {draws.Triangles} triangles"));
                if (draws.IndirectCalls > 0 && path != PbrDrawPath.GpuDriven)
                    line.Append(Invariant($" ({draws.IndirectCalls} indirect)"));
                line.Append(';');
            }
            var pipelines = report.Pipelines(pass);
            line.Append(Invariant($" pipelines bound {pipelines.Binds} times"));
            if (pipelines.Unused > 0) line.Append(Invariant($" ({pipelines.Unused} for no draw)"));
            line.Append(';');
            var runs = report.Runs(pass);
            if (runs.Views > 0)
                line.Append(Invariant($" runs {runs.Runs} in {runs.Views} views, breaks {runs.MaterialBreaks} material, {runs.PipelineBreaks} pipeline, {runs.BufferBreaks} buffer;"));
            yield return line.ToString().TrimEnd(';') + ".";
        }
    }

    private static string Culled(PbrCullCounts counts) => string.Join("; ", Enum.GetValues<PbrCullView>().Select(view =>
        $"{view} {string.Join(", ", Enum.GetValues<PbrCullReason>()
            .Where(reason => reason != PbrCullReason.Occlusion || view == PbrCullView.Camera)
            .Select(reason => Invariant($"{counts[view, reason]} {reason}")))}"));

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
