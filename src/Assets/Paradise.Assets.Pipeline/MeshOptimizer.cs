using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Paradise.Assets.Pipeline;

/// <summary>meshoptimizer's simplifier options, as <c>meshopt_Simplify*</c> of 1.3 numbers them.</summary>
[Flags]
internal enum SimplifyOptions : uint
{
    None = 0,

    /// <summary>Keeps vertices on open edges where they are, for a part of a larger mesh.</summary>
    LockBorder = 1 << 0,

    /// <summary>The indices use few of the vertices; errors are then relative to the used ones' extent.</summary>
    Sparse = 1 << 1,

    /// <summary>The error limit and the reported error are in the positions' unit, not relative to the mesh's extent.</summary>
    ErrorAbsolute = 1 << 2,

    /// <summary>Removes disconnected parts smaller than the error.</summary>
    Prune = 1 << 3,

    /// <summary>Evener triangles, at some cost in quality.</summary>
    Regularize = 1 << 4,

    /// <summary>Collapses across attribute seams, except at vertices flagged <see cref="SimplifyVertex.Protect"/>.</summary>
    Permissive = 1 << 5,
}

/// <summary>Per-vertex flags of <see cref="MeshOptimizer.SimplifyWithAttributes"/>.</summary>
[Flags]
internal enum SimplifyVertex : byte
{
    None = 0,

    /// <summary>The vertex stays.</summary>
    Lock = 1 << 0,

    /// <summary>Keeps an attribute seam here under <see cref="SimplifyOptions.Permissive"/>.</summary>
    Protect = 1 << 1,

    /// <summary>The vertex is likelier to stay.</summary>
    Priority = 1 << 2,
}

/// <summary>meshoptimizer over spans: every argument is checked before native code sees it, and every result is an array the caller owns.</summary>
/// <remarks>
/// Vertices are interleaved floats with the position in the first three. Every method is a pure function of its
/// arguments, returns the same bits on every host (the libraries are one compiler's, without fused multiply-adds) and
/// may run on any thread. Empty input returns empty output without loading the library.
/// </remarks>
internal static unsafe class MeshOptimizer
{
    /// <summary>meshoptimizer's own limit on a vertex, 256 bytes.</summary>
    private const int MaxFloatsPerVertex = 64;

    private const int MaxAttributes = 32;

    private static readonly byte[] s_manifest = ReadManifest();

    /// <summary>The pinned upstream release.</summary>
    public static string Version { get; } = ManifestVersion();

    /// <summary>The release and a digest of its manifest, which names the commit, the compiler, its flags and every library's checksum: the same on every host, and different when any library may be.</summary>
    public static string Identity { get; } = $"meshoptimizer={Version} {Convert.ToHexStringLower(SHA256.HashData(s_manifest))}";

    /// <summary>Why this host cannot run the optimizer, with what to do about it; null when it can.</summary>
    public static string? Problem => s_problem.Value;

    private static readonly Lazy<string?> s_problem = new(() => ProblemOf(() => MeshoptNative.SimplifyScale(null, 0, 3 * sizeof(float))));

    internal static string? ProblemOf(Action call)
    {
        try
        {
            call();
            return null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Only the first line: the rest is every path the loader tried.
            return $"meshoptimizer {Version} does not load on this host ({MeshoptNative.Host}): {error.Message.Split('\n')[0].TrimEnd('\r', '.', ':', ' ')}. "
                + $"The pipeline ships it for {string.Join(", ", Hosts())}; build the assets on one of those, or take the optimization out of the sidecar";
        }
    }

    /// <summary>A new index for every vertex, the same one for bitwise equal vertices, in the order the indices first use them; <see cref="uint.MaxValue"/> for a vertex no index uses.</summary>
    public static uint[] GenerateVertexRemap(ReadOnlySpan<uint> indices, ReadOnlySpan<float> vertices, int floatsPerVertex, out int uniqueVertices)
    {
        var vertexCount = CheckGeometry(indices, vertices, floatsPerVertex);
        var remap = new uint[vertexCount];
        Array.Fill(remap, uint.MaxValue);
        uniqueVertices = 0;
        if (indices.IsEmpty) return remap;

        fixed (uint* destination = remap, source = indices)
        fixed (float* vertex = vertices)
        {
            uniqueVertices = checked((int)MeshoptNative.GenerateVertexRemap(destination, source, (nuint)indices.Length, vertex, (nuint)vertexCount, Bytes(floatsPerVertex)));
        }

        return remap;
    }

    /// <summary>The vertices <paramref name="remap"/> keeps, at their new indices.</summary>
    public static float[] RemapVertices(ReadOnlySpan<float> vertices, int floatsPerVertex, ReadOnlySpan<uint> remap, int uniqueVertices)
    {
        var vertexCount = CheckVertices(vertices, floatsPerVertex);
        if (remap.Length != vertexCount) throw new ArgumentException($"The remap has {remap.Length} entries for {vertexCount} vertices.", nameof(remap));
        ArgumentOutOfRangeException.ThrowIfNegative(uniqueVertices);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(uniqueVertices, vertexCount);
        foreach (var target in remap)
        {
            if (target != uint.MaxValue && target >= (uint)uniqueVertices) throw new ArgumentException($"The remap names vertex {target} of {uniqueVertices}.", nameof(remap));
        }

        var result = new float[uniqueVertices * floatsPerVertex];
        if (result.Length == 0) return result;
        fixed (float* destination = result, source = vertices)
        fixed (uint* map = remap)
        {
            MeshoptNative.RemapVertexBuffer(destination, source, (nuint)vertexCount, Bytes(floatsPerVertex), map);
        }

        return result;
    }

    /// <summary>The indices, each through <paramref name="remap"/>.</summary>
    public static uint[] RemapIndices(ReadOnlySpan<uint> indices, ReadOnlySpan<uint> remap)
    {
        CheckIndices(indices, remap.Length);
        foreach (var index in indices)
        {
            if (remap[(int)index] == uint.MaxValue) throw new ArgumentException($"The remap drops vertex {index}, which an index uses.", nameof(remap));
        }

        var result = new uint[indices.Length];
        if (result.Length == 0) return result;
        fixed (uint* destination = result, source = indices, map = remap)
        {
            MeshoptNative.RemapIndexBuffer(destination, source, (nuint)indices.Length, map);
        }

        return result;
    }

    /// <summary>The same triangles, each with its corners as they were, in an order that reuses transformed vertices.</summary>
    public static uint[] OptimizeVertexCache(ReadOnlySpan<uint> indices, int vertexCount)
    {
        CheckTriangles(indices, vertexCount);
        var result = new uint[indices.Length];
        if (result.Length == 0) return result;
        fixed (uint* destination = result, source = indices)
        {
            MeshoptNative.OptimizeVertexCache(destination, source, (nuint)indices.Length, (nuint)vertexCount);
        }

        return result;
    }

    /// <summary>The same triangles in an order that shades fewer hidden pixels.</summary>
    /// <param name="indices">What <see cref="OptimizeVertexCache"/> returned: runs of it are moved whole.</param>
    /// <param name="threshold">How much worse than its input the order may use the vertex cache: 1.05 is 5%.</param>
    public static uint[] OptimizeOverdraw(ReadOnlySpan<uint> indices, ReadOnlySpan<float> vertices, int floatsPerVertex, float threshold)
    {
        var vertexCount = CheckGeometry(indices, vertices, floatsPerVertex);
        if (!float.IsFinite(threshold) || threshold < 1f) throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "The threshold is a ratio of at least 1.");
        CheckPositions(vertices, floatsPerVertex);
        var result = new uint[indices.Length];
        if (result.Length == 0) return result;
        fixed (uint* destination = result, source = indices)
        fixed (float* position = vertices)
        {
            MeshoptNative.OptimizeOverdraw(destination, source, (nuint)indices.Length, position, (nuint)vertexCount, Bytes(floatsPerVertex), threshold);
        }

        return result;
    }

    /// <summary>The vertices in the order the indices first use them, without those no index uses, and the indices to match.</summary>
    public static (float[] Vertices, uint[] Indices) OptimizeVertexFetch(ReadOnlySpan<uint> indices, ReadOnlySpan<float> vertices, int floatsPerVertex)
    {
        var vertexCount = CheckGeometry(indices, vertices, floatsPerVertex);
        if (indices.IsEmpty) return ([], []);
        var resultIndices = indices.ToArray();
        var resultVertices = new float[vertices.Length];
        nuint used;
        fixed (float* destination = resultVertices, source = vertices)
        fixed (uint* index = resultIndices)
        {
            used = MeshoptNative.OptimizeVertexFetch(destination, index, (nuint)indices.Length, source, (nuint)vertexCount, Bytes(floatsPerVertex));
        }

        return (resultVertices[..checked((int)used * floatsPerVertex)], resultIndices);
    }

    /// <summary>Fewer triangles over the same vertices, by position alone.</summary>
    /// <param name="targetIndexCount">Where to stop; topology or <paramref name="targetError"/> can stop it sooner, so read the result's length.</param>
    /// <param name="targetError">The largest deviation allowed, relative to the mesh's extent unless <see cref="SimplifyOptions.ErrorAbsolute"/>: 0.01 is 1%.</param>
    /// <param name="error">The deviation reached, in the unit of <paramref name="targetError"/>; <see cref="SimplifyScale"/> turns a relative one into the positions' unit.</param>
    public static uint[] Simplify(
        ReadOnlySpan<uint> indices, ReadOnlySpan<float> vertices, int floatsPerVertex, int targetIndexCount, float targetError, SimplifyOptions options, out float error)
        => SimplifyWithAttributes(indices, vertices, floatsPerVertex, [], 0, [], [], targetIndexCount, targetError, options, out error);

    /// <summary><see cref="Simplify"/> that also weighs the change of vertex attributes.</summary>
    /// <param name="attributes">The first vertex's first attribute; for interleaved vertices, the vertices from that float on.</param>
    /// <param name="floatsPerAttributeVertex">The floats from one vertex's attributes to the next's.</param>
    /// <param name="attributeWeights">One weight per attribute, at most 32: how much a change of 1 in it counts against a deviation of the mesh's whole extent.</param>
    /// <param name="vertexLock">One entry per vertex, or empty for none.</param>
    /// <inheritdoc cref="Simplify"/>
    public static uint[] SimplifyWithAttributes(
        ReadOnlySpan<uint> indices, ReadOnlySpan<float> vertices, int floatsPerVertex,
        ReadOnlySpan<float> attributes, int floatsPerAttributeVertex, ReadOnlySpan<float> attributeWeights, ReadOnlySpan<SimplifyVertex> vertexLock,
        int targetIndexCount, float targetError, SimplifyOptions options, out float error)
    {
        var vertexCount = CheckGeometry(indices, vertices, floatsPerVertex);
        CheckPositions(vertices, floatsPerVertex);
        ArgumentOutOfRangeException.ThrowIfNegative(targetIndexCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(targetIndexCount, indices.Length);
        if (!(targetError >= 0f)) throw new ArgumentOutOfRangeException(nameof(targetError), targetError, "The error limit is not negative.");
        CheckAttributes(attributes, floatsPerAttributeVertex, attributeWeights, vertexCount);
        if (!vertexLock.IsEmpty && vertexLock.Length != vertexCount) throw new ArgumentException($"{vertexLock.Length} vertex flags for {vertexCount} vertices.", nameof(vertexLock));

        error = 0f;
        if (indices.IsEmpty) return [];

        // The simplifier needs room for its input, whatever the target.
        var result = new uint[indices.Length];
        nuint count;
        fixed (uint* destination = result, source = indices)
        fixed (float* position = vertices, attribute = attributes, weight = attributeWeights, reached = &error)
        fixed (byte* flags = MemoryMarshal.AsBytes(vertexLock))
        {
            count = attributeWeights.IsEmpty && vertexLock.IsEmpty
                ? MeshoptNative.Simplify(
                    destination, source, (nuint)indices.Length, position, (nuint)vertexCount, Bytes(floatsPerVertex),
                    (nuint)targetIndexCount, targetError, (uint)options, reached)
                : MeshoptNative.SimplifyWithAttributes(
                    destination, source, (nuint)indices.Length, position, (nuint)vertexCount, Bytes(floatsPerVertex),
                    attribute, Bytes(floatsPerAttributeVertex), weight, (nuint)attributeWeights.Length, flags,
                    (nuint)targetIndexCount, targetError, (uint)options, reached);
        }

        return result[..checked((int)count)];
    }

    /// <summary>The mesh's extent, by which a relative error is multiplied to give one in the positions' unit.</summary>
    public static float SimplifyScale(ReadOnlySpan<float> vertices, int floatsPerVertex)
    {
        var vertexCount = CheckVertices(vertices, floatsPerVertex);
        CheckPositions(vertices, floatsPerVertex);
        if (vertexCount == 0) return 0f;
        fixed (float* position = vertices)
        {
            return MeshoptNative.SimplifyScale(position, (nuint)vertexCount, Bytes(floatsPerVertex));
        }
    }

    /// <summary>What a FIFO cache of <paramref name="cacheSize"/> vertices makes of the order.</summary>
    public static VertexCacheStatistics AnalyzeVertexCache(ReadOnlySpan<uint> indices, int vertexCount, int cacheSize = 16)
    {
        CheckTriangles(indices, vertexCount);
        ArgumentOutOfRangeException.ThrowIfLessThan(cacheSize, 3);
        if (indices.IsEmpty) return default;
        fixed (uint* source = indices)
        {
            return MeshoptNative.AnalyzeVertexCache(source, (nuint)indices.Length, (nuint)vertexCount, (uint)cacheSize, 0, 0);
        }
    }

    private static nuint Bytes(int floats) => (nuint)floats * sizeof(float);

    private static int CheckGeometry(ReadOnlySpan<uint> indices, ReadOnlySpan<float> vertices, int floatsPerVertex)
    {
        var vertexCount = CheckVertices(vertices, floatsPerVertex);
        CheckTriangles(indices, vertexCount);
        return vertexCount;
    }

    private static int CheckVertices(ReadOnlySpan<float> vertices, int floatsPerVertex)
    {
        if (floatsPerVertex is < 3 or > MaxFloatsPerVertex) throw new ArgumentOutOfRangeException(nameof(floatsPerVertex), floatsPerVertex, $"A vertex is 3 to {MaxFloatsPerVertex} floats.");
        if (vertices.Length % floatsPerVertex != 0) throw new ArgumentException($"{vertices.Length} floats is not a whole number of {floatsPerVertex}-float vertices.", nameof(vertices));
        return vertices.Length / floatsPerVertex;
    }

    private static void CheckTriangles(ReadOnlySpan<uint> indices, int vertexCount)
    {
        if (indices.Length % 3 != 0) throw new ArgumentException($"{indices.Length} indices is not a whole number of triangles.", nameof(indices));
        CheckIndices(indices, vertexCount);
    }

    private static void CheckIndices(ReadOnlySpan<uint> indices, int vertexCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vertexCount);
        foreach (var index in indices)
        {
            if (index >= (uint)vertexCount) throw new ArgumentException($"An index names vertex {index} of {vertexCount}.", nameof(indices));
        }
    }

    /// <summary>The algorithms that compare positions have no defined result for NaN or infinity.</summary>
    private static void CheckPositions(ReadOnlySpan<float> vertices, int floatsPerVertex)
    {
        for (var at = 0; at < vertices.Length; at += floatsPerVertex)
        {
            if (!float.IsFinite(vertices[at]) || !float.IsFinite(vertices[at + 1]) || !float.IsFinite(vertices[at + 2]))
            {
                throw new ArgumentException($"Vertex {at / floatsPerVertex}'s position is not finite.", nameof(vertices));
            }
        }
    }

    private static void CheckAttributes(ReadOnlySpan<float> attributes, int floatsPerVertex, ReadOnlySpan<float> weights, int vertexCount)
    {
        if (weights.Length > MaxAttributes) throw new ArgumentException($"{weights.Length} attributes; the simplifier takes at most {MaxAttributes}.", nameof(weights));
        foreach (var weight in weights)
        {
            if (!float.IsFinite(weight) || weight < 0f) throw new ArgumentException($"An attribute's weight is {weight}; it is finite and not negative.", nameof(weights));
        }

        if (weights.IsEmpty) return;
        if (floatsPerVertex < weights.Length || floatsPerVertex > MaxFloatsPerVertex)
        {
            throw new ArgumentOutOfRangeException(nameof(floatsPerVertex), floatsPerVertex, $"{weights.Length} attributes are {weights.Length} to {MaxFloatsPerVertex} floats apart.");
        }

        if (vertexCount == 0) return;
        if (attributes.Length < ((long)vertexCount - 1) * floatsPerVertex + weights.Length)
        {
            throw new ArgumentException($"{attributes.Length} floats hold no {weights.Length} attributes, {floatsPerVertex} floats apart, for each of {vertexCount} vertices.", nameof(attributes));
        }

        for (var vertex = 0; vertex < vertexCount; vertex++)
        {
            foreach (var value in attributes.Slice(vertex * floatsPerVertex, weights.Length))
            {
                if (!float.IsFinite(value)) throw new ArgumentException($"Vertex {vertex} has an attribute that is not finite.", nameof(attributes));
            }
        }
    }

    private static byte[] ReadManifest()
    {
        using var stream = typeof(MeshOptimizer).Assembly.GetManifestResourceStream("meshoptimizer.manifest.json")
            ?? throw new InvalidOperationException("The pipeline was built without meshoptimizer.manifest.json.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static string ManifestVersion()
    {
        using var manifest = JsonDocument.Parse(s_manifest);
        return manifest.RootElement.GetProperty("version").GetString()!;
    }

    private static List<string> Hosts()
    {
        using var manifest = JsonDocument.Parse(s_manifest);
        return [.. manifest.RootElement.GetProperty("libraries").EnumerateObject().Select(library => library.Name)];
    }
}
