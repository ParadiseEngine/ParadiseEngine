namespace Paradise.Rendering;

/// <summary>What <see cref="IReadbackRenderer.TryReadPassTimings"/> found for a frame.</summary>
public enum FrameTimingStatus
{
    /// <summary>The GPU has not finished the frame, or its timings are not yet mapped: ask again later.</summary>
    Pending,

    /// <summary>The timings are in the result.</summary>
    Read,

    /// <summary>The frame was not timed, or later frames took the place its timings were kept in before they were read.</summary>
    Missed,
}

/// <summary>One presenting frame's GPU timings.</summary>
/// <param name="Passes">GPU milliseconds of each pass, as <see cref="IReadbackRenderer.ReadPassTimings"/> gives them.</param>
/// <param name="Frame">GPU milliseconds from the start of the frame's first pass to the end of its last, where the
/// backend's timestamps of every queue the frame used can be compared; null where they cannot.</param>
/// <remarks><paramref name="Frame"/> is not the sum of <paramref name="Passes"/>: passes can overlap or wait, so their
/// intervals can add up to more or less than the frame (#487).</remarks>
public readonly record struct FramePassTimings(double[] Passes, double? Frame);
