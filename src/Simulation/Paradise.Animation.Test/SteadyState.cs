namespace Paradise.Animation.Test;

/// <summary>Measures the managed bytes a frame loop allocates on the calling thread once warm.</summary>
internal static class SteadyState
{
    /// <summary>The fewest bytes any of a few measured windows allocated, after <paramref name="warmUp"/> frames.</summary>
    /// <remarks>An allocation every frame, or every few, shows in each window. On a loaded CI runner a single
    /// window has occasionally been charged 1.6 to 2.9 KB the loop never allocated anywhere else; taking the
    /// smallest window keeps that one-off from failing a loop that is allocation-free.</remarks>
    public static long AllocatedBytes(Action<int> frames, int warmUp = 100, int window = 200, int windows = 3)
    {
        frames(warmUp);
        var fewest = long.MaxValue;
        for (var i = 0; i < windows && fewest != 0; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            frames(window);
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return fewest;
    }
}
