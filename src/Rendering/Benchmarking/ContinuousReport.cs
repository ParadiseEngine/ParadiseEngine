using System.Globalization;

namespace Paradise.Rendering.Benchmarking;

/// <summary>Markdown cells and notes for a continuous run, the same in both rendering benchmarks.</summary>
internal static class ContinuousReport
{
    /// <summary>The columns after a tool's own leading ones; <paramref name="cpuColumns"/> name its CPU medians.</summary>
    public static string Header(params string[] cpuColumns) =>
        "Run | FPS | Interval p50 ms | p95 ms | p99 ms | Max ms | Stalls | "
        + string.Concat(cpuColumns.Select(c => c + " p50 ms | "))
        + "Pass sum p50 ms | GPU frame p50 ms | Missed | In flight |";

    /// <summary>The header's alignment row for those columns.</summary>
    public static string Rule(int cpuColumns) => "---|" + string.Concat(Enumerable.Repeat("---:|", 10 + cpuColumns));

    /// <summary>One run's cells for <see cref="Header"/>; a control run prints <c>off</c> for what it does not measure.</summary>
    public static string Cells(ContinuousSummary summary, bool control, params double[] cpu)
    {
        var interval = summary.Interval;
        var measured = control
            ? string.Concat(cpu.Select(_ => "off | ")) + "off | off | off | off |"
            : string.Concat(cpu.Select(ms => Ms(ms) + " | "))
                + $"{Ms(summary.PassSumP50)} | {Ms(summary.GpuFrameP50)} | {summary.TimingsMissed} | {summary.MaxInFlight} |";
        return string.Create(CultureInfo.InvariantCulture,
            $"{(control ? "control" : "measured")} | {summary.FramesPerSecond:0.0} | {interval.P50:0.00} | {interval.P95:0.00} | {interval.P99:0.00} | {interval.Max:0.00} | {summary.Stalls.Length} | {measured}");
    }

    /// <summary>Notes under a run's row: its frames, the stalls with their frame IDs, and its CPU phases.</summary>
    /// <param name="phaseNames">The names of the run's CPU phases, in order.</param>
    /// <param name="listed">How many stalls to list by frame.</param>
    public static IEnumerable<string> Notes(ContinuousSummary summary, bool control, string[] phaseNames, int listed = 10)
    {
        var accounted = $"  frames {summary.FirstFrame}-{summary.LastFrame}";
        if (summary.Unsubmitted > 0) accounted += $", {summary.Unsubmitted} not submitted";
        if (summary.Unfinished > 0) accounted += $", {summary.Unfinished} not seen to finish";
        if (!control) accounted += $", {summary.TimingsRead} timed samples read, {summary.TimingsMissed} missed";
        yield return accounted;
        if (summary.Stalls.Length > 0)
        {
            var stalls = summary.Stalls.Take(listed).Select(stall => string.Create(CultureInfo.InvariantCulture,
                $"#{stall.Frame} {stall.Interval:0.00}") + (control ? "" : $" ({Phases(phaseNames, stall.CpuPhases)})"));
            var more = summary.Stalls.Length > listed ? $", and {summary.Stalls.Length - listed} more" : "";
            yield return string.Create(CultureInfo.InvariantCulture,
                $"  stalls (over {summary.StallThreshold:0.00} ms): {string.Join(", ", stalls)}{more}");
        }
        if (!control && phaseNames.Length > 0)
        {
            yield return "  CPU p50/p95 ms: " + string.Join(", ", phaseNames.Select((name, p) =>
                string.Create(CultureInfo.InvariantCulture, $"{name} {summary.CpuP50[p]:0.00}/{summary.CpuP95[p]:0.00}")));
        }
    }

    /// <summary>Milliseconds to two places, or <c>n/a</c>.</summary>
    public static string Ms(double? ms) => ms is { } value ? value.ToString("0.00", CultureInfo.InvariantCulture) : "n/a";

    private static string Phases(string[] names, double[] values) =>
        string.Join(", ", names.Select((name, p) => string.Create(CultureInfo.InvariantCulture, $"{name} {values[p]:0.00}")));
}
