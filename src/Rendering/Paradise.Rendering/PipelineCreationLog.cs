using System.Runtime.InteropServices;

namespace Paradise.Rendering;

/// <summary>Which <see cref="IRenderer"/> call built a pipeline.</summary>
public enum PipelineKind : byte
{
    Render,
    DepthOnly,
    Compute,
    Mesh,
    RayTracing,
}

/// <summary>Whether the backend's pipeline cache already held what a pipeline needed.</summary>
public enum PipelineCacheOutcome : byte
{
    /// <summary>The backend cannot tell: it keeps no cache, the driver gives no feedback, or nothing was looked up.</summary>
    Unknown,

    /// <summary>The pipeline was compiled.</summary>
    Miss,

    /// <summary>Some of it was in the cache and the rest was compiled.</summary>
    /// <remarks>Dawn caches each shader stage's compiled code and the pipeline apart, so a pipeline can find its
    /// vertex stage, compiled for another pipeline, and compile the rest.</remarks>
    Partial,

    /// <summary>Everything the backend looked up was in the cache.</summary>
    Hit,
}

/// <summary>One pipeline a backend built: what it is, how long the call that built it took, and what the cache gave.</summary>
/// <param name="Sequence">Its place among every pipeline the backend built, from 0.</param>
/// <param name="Program">The program's <see cref="ShaderProgramDesc.Name"/>; null for a program without one.</param>
/// <param name="EntryPoint">The vertex, compute, mesh or ray generation entry point.</param>
/// <param name="FragmentEntryPoint">The fragment entry point; null for a pipeline without one.</param>
/// <param name="Duration">What its caller waited for: the whole call that built it, shader modules and layouts included,
/// or, for a backend that builds pipelines while frames go on, the call that created it and the wait of the stream that
/// first bound it. Pipelines built at the same time overlap, so their durations add up to the wait, not the work.</param>
public readonly record struct PipelineCreation(
    long Sequence,
    PipelineKind Kind,
    string? Program,
    string? EntryPoint,
    string? FragmentEntryPoint,
    TimeSpan Duration,
    PipelineCacheOutcome Cache);

/// <summary>A point in a <see cref="PipelineCreationLog"/>, which <see cref="PipelineCreationLog.Since"/> measures from.</summary>
public readonly record struct PipelineCreationMark(long Sequence, TimeSpan Elapsed);

/// <summary>Consecutive pipelines a backend built: the first one's sequence, how many, and their summed time.</summary>
public readonly record struct PipelineCreationRange(long First, int Count, TimeSpan Duration);

/// <summary>The pipelines a backend built, counted and timed always and kept one by one while <see cref="Recording"/>.</summary>
/// <remarks>A pipeline that reuses one built earlier from the same content is not built again and is not
/// reported. Written and read on the render thread, which owns the backend. Counting allocates nothing; recording
/// grows a list, so it allocates only while someone reads the records.</remarks>
public sealed class PipelineCreationLog
{
    private readonly List<PipelineCreation> _records = [];
    private TimeSpan _elapsed;

    /// <summary>Pipelines built since the backend was created.</summary>
    public long Count { get; private set; }

    /// <summary>The time every pipeline built so far took.</summary>
    public TimeSpan Duration => _elapsed;

    /// <summary>Whether each pipeline built from now on is kept in <see cref="Records"/>; off by default.</summary>
    public bool Recording { get; set; }

    /// <summary>The pipelines kept while <see cref="Recording"/>, in the order they were built.</summary>
    /// <remarks>Valid until the next pipeline is built or <see cref="Clear"/>.</remarks>
    public ReadOnlySpan<PipelineCreation> Records => CollectionsMarshal.AsSpan(_records);

    /// <summary>Where the log stands now.</summary>
    public PipelineCreationMark Mark() => new(Count, _elapsed);

    /// <summary>The pipelines built since <paramref name="mark"/>.</summary>
    public PipelineCreationRange Since(in PipelineCreationMark mark) =>
        new(mark.Sequence, checked((int)(Count - mark.Sequence)), _elapsed - mark.Elapsed);

    /// <summary>The kept records of the pipelines in <paramref name="range"/>; fewer than its count when some
    /// were built while <see cref="Recording"/> was off.</summary>
    /// <remarks>Valid until the next pipeline is built or <see cref="Clear"/>.</remarks>
    public ReadOnlySpan<PipelineCreation> RecordsOf(in PipelineCreationRange range)
    {
        var records = Records;
        var start = FirstAtOrAfter(records, range.First);
        var end = FirstAtOrAfter(records, range.First + range.Count);
        return records[start..end];
    }

    /// <summary>Drops the kept records; <see cref="Count"/> and <see cref="Duration"/> go on.</summary>
    public void Clear() => _records.Clear();

    /// <summary>Reports a pipeline the backend built.</summary>
    /// <remarks>Backends call this once for each native pipeline they build, after building it.</remarks>
    public void Record(PipelineKind kind, string? program, string? entryPoint, string? fragmentEntryPoint, TimeSpan duration,
        PipelineCacheOutcome cache)
    {
        if (Recording) _records.Add(new PipelineCreation(Count, kind, program, entryPoint, fragmentEntryPoint, duration, cache));
        Count++;
        _elapsed += duration;
    }

    private static int FirstAtOrAfter(ReadOnlySpan<PipelineCreation> records, long sequence)
    {
        var low = 0;
        var high = records.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (records[middle].Sequence < sequence) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}
