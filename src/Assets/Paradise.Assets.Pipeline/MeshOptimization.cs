using System.Numerics;
using System.Runtime.InteropServices;

using Paradise.Assets.Mesh;

namespace Paradise.Assets.Pipeline;

/// <summary>Reorders a cooked mesh for the GPU without changing what it draws: the same triangles, with the same corners in the same order, over bitwise the same vertices.</summary>
/// <remarks>
/// Each draw is optimized alone, so no triangle or vertex crosses into another; the draws keep their order, counts and
/// identities, and the skin is untouched. Vertices no triangle uses are dropped, and the bounds are those of the
/// vertices that remain.
/// </remarks>
internal static class MeshOptimization
{
    /// <exception cref="InvalidDataException">A position the overdraw step would sort by is not finite.</exception>
    public static MeshData Apply(MeshData mesh, MeshOptimizationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var stride = mesh.FloatsPerVertex;
        var vertices = new List<float>(mesh.Vertices.Length);
        var indices = new List<uint>(mesh.Indices.Length);
        var draws = new List<MeshDrawData>(mesh.Draws.Count);
        foreach (var draw in mesh.Draws)
        {
            var (drawVertices, drawIndices) = Extract(mesh, draw);

            // The cook keeps a malformed draw's one or two trailing corners; there is no triangle order to improve.
            if (drawIndices.Length % 3 == 0) (drawVertices, drawIndices) = Optimize(drawVertices, drawIndices, stride, settings, draw);

            var first = (uint)(vertices.Count / stride);
            draws.Add(draw with { FirstIndex = (uint)indices.Count });
            vertices.AddRange(drawVertices);
            foreach (var index in drawIndices) indices.Add(first + index);
        }

        var (min, max) = vertices.Count == 0 ? (mesh.BoundsMin, mesh.BoundsMax) : Bounds(CollectionsMarshal.AsSpan(vertices), stride);
        return mesh with { Vertices = [.. vertices], Indices = [.. indices], Draws = draws, BoundsMin = min, BoundsMax = max };
    }

    /// <summary>The vertices a 16-entry FIFO cache misses over every draw, which each start with it empty, and the triangles drawn.</summary>
    public static (long Transformed, long Triangles) VertexCache(MeshData mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        long transformed = 0, triangles = 0;
        foreach (var draw in mesh.Draws)
        {
            var (vertices, indices) = Extract(mesh, draw);
            if (indices.Length % 3 != 0) continue;
            transformed += MeshOptimizer.AnalyzeVertexCache(indices, vertices.Length / mesh.FloatsPerVertex).VerticesTransformed;
            triangles += indices.Length / 3;
        }

        return (transformed, triangles);
    }

    private static (float[] Vertices, uint[] Indices) Optimize(float[] vertices, uint[] indices, int stride, MeshOptimizationSettings settings, MeshDrawData draw)
    {
        if (settings.Deduplicate)
        {
            var remap = MeshOptimizer.GenerateVertexRemap(indices, vertices, stride, out var unique);
            indices = MeshOptimizer.RemapIndices(indices, remap);
            vertices = MeshOptimizer.RemapVertices(vertices, stride, remap, unique);
        }

        if (settings.VertexCache) indices = MeshOptimizer.OptimizeVertexCache(indices, vertices.Length / stride);
        if (settings.Overdraw is { } threshold)
        {
            try
            {
                indices = MeshOptimizer.OptimizeOverdraw(indices, vertices, stride, threshold);
            }
            catch (ArgumentException error)
            {
                throw new InvalidDataException($"draw '{draw.Name}' (slot {draw.MaterialSlot}) cannot take the overdraw step: {error.Message}", error);
            }
        }

        // Last, as it follows the final triangle order.
        return settings.VertexFetch ? MeshOptimizer.OptimizeVertexFetch(indices, vertices, stride) : (vertices, indices);
    }

    /// <summary>The draw's own vertices, in the order the mesh has them, and its indices into those.</summary>
    private static (float[] Vertices, uint[] Indices) Extract(MeshData mesh, MeshDrawData draw)
    {
        var source = mesh.Indices.AsSpan(checked((int)draw.FirstIndex), checked((int)draw.IndexCount));
        if (source.IsEmpty) return ([], []);
        uint low = uint.MaxValue, high = 0;
        foreach (var index in source)
        {
            low = Math.Min(low, index);
            high = Math.Max(high, index);
        }

        // Over the range the draw spans, not the whole mesh, so many draws cost no more than one.
        var local = new int[checked((int)(high - low)) + 1];
        foreach (var index in source) local[index - low] = 1;
        var count = 0;
        for (var i = 0; i < local.Length; i++) local[i] = local[i] == 0 ? -1 : count++;

        var stride = mesh.FloatsPerVertex;
        var vertices = new float[count * stride];
        for (var i = 0; i < local.Length; i++)
        {
            if (local[i] >= 0) mesh.Vertices.AsSpan(((int)low + i) * stride, stride).CopyTo(vertices.AsSpan(local[i] * stride));
        }

        var indices = new uint[source.Length];
        for (var i = 0; i < indices.Length; i++) indices[i] = (uint)local[source[i] - low];
        return (vertices, indices);
    }

    private static (Vector3 Min, Vector3 Max) Bounds(ReadOnlySpan<float> vertices, int stride)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var at = 0; at < vertices.Length; at += stride)
        {
            var position = new Vector3(vertices.Slice(at, 3));
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
        }

        return (min, max);
    }
}
