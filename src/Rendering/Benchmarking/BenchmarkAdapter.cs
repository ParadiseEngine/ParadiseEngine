namespace Paradise.Rendering.Benchmarking;

/// <summary>A benchmark was about to measure a software adapter it was not asked to measure.</summary>
internal sealed class SoftwareAdapterException(string message) : Exception(message);

/// <summary>Names the adapter each backend of a benchmark runs on, and refuses a software one (WARP, lavapipe) unless
/// the run asks for it: a table measured on one reads like any other (#595).</summary>
/// <remarks>Shared by the rendering benchmarks as linked source. The adapter is read from the renderers a benchmark
/// creates anyway, never from one created to ask: a device made first would shorten the start-up a run measures.</remarks>
internal static class BenchmarkAdapter
{
    /// <summary>The option that lets a run measure a software adapter: <c>--software-adapter true</c>.</summary>
    public const string Option = "--software-adapter";

    private static readonly HashSet<string> s_printed = new(StringComparer.Ordinal);

    /// <summary>Whether a software adapter is measured rather than refused.</summary>
    public static bool AllowSoftware { get; set; }

    /// <summary>Why a benchmark does not measure <paramref name="adapter"/>, or null where it does.</summary>
    public static string? Refusal(string label, GpuAdapterInfo? adapter, bool allowSoftware)
    {
        if (allowSoftware || adapter is not { IsSoftware: true }) return null;
        return $"{label} runs on a software adapter: {adapter}. Its numbers say nothing of a GPU; "
            + $"fix the GPU or its driver, or pass {Option} true to measure it anyway.";
    }

    /// <summary>The line that names <paramref name="adapter"/> in a benchmark's output.</summary>
    public static string Line(string label, GpuAdapterInfo? adapter) =>
        $"{label} adapter: {adapter?.ToString() ?? "not reported by the backend"}";

    /// <summary>Prints the renderer's adapter, the first time <paramref name="label"/> shows it, and returns the
    /// renderer; disposes it and throws where the adapter is refused.</summary>
    /// <exception cref="SoftwareAdapterException">The adapter is a software one and <see cref="AllowSoftware"/> is off.</exception>
    public static T Check<T>(string label, T renderer) where T : IRenderer, IDisposable
    {
        var adapter = renderer.Adapter;
        var line = Line(label, adapter);
        bool first;
        lock (s_printed) first = s_printed.Add(line);
        if (first) Console.WriteLine(line);
        if (Refusal(label, adapter, AllowSoftware) is not { } refusal) return renderer;
        renderer.Dispose();
        throw new SoftwareAdapterException(refusal);
    }
}
