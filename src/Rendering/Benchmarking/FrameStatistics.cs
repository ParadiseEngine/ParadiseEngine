namespace Paradise.Rendering.Benchmarking;

/// <summary>Percentiles of frame intervals and the frames that stall.</summary>
/// <remarks>Shared by the rendering benchmarks as linked source, so a test project reaches it without a GPU.</remarks>
internal static class FrameStatistics
{
    /// <summary>The nearest-rank percentile of <paramref name="sorted"/>: its smallest value with at least
    /// <paramref name="percent"/>% of the values at or below it.</summary>
    /// <remarks>Never interpolates, so it is always a frame that happened. Below 100 values the 99th percentile is
    /// the largest; tail percentiles need long captures.</remarks>
    /// <param name="sorted">The values in ascending order.</param>
    /// <param name="percent">Above 0 and at most 100.</param>
    public static double Percentile(ReadOnlySpan<double> sorted, double percent)
    {
        if (sorted.IsEmpty) throw new ArgumentException("A percentile needs at least one value.", nameof(sorted));
        if (!(percent > 0 && percent <= 100)) throw new ArgumentOutOfRangeException(nameof(percent), percent, "Use a percentage above 0 and at most 100.");
        // Multiplied before dividing, so whole percentages of whole counts land on exact ranks.
        var rank = (int)Math.Ceiling(percent * sorted.Length / 100.0);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }

    /// <summary>The indices, in order, of the intervals longer than <paramref name="factor"/> times
    /// <paramref name="median"/>.</summary>
    public static int[] Stalls(ReadOnlySpan<double> intervals, double median, double factor)
    {
        if (!(factor > 1)) throw new ArgumentOutOfRangeException(nameof(factor), factor, "A stall is a multiple of the median above one.");
        var threshold = median * factor;
        var stalls = new List<int>();
        for (var i = 0; i < intervals.Length; i++)
            if (intervals[i] > threshold) stalls.Add(i);
        return [.. stalls];
    }

    /// <summary>The values sorted into a new array.</summary>
    public static double[] Sorted(ReadOnlySpan<double> values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return sorted;
    }
}
