using System.Numerics;

namespace Paradise.Assets.Gltf;

/// <summary>Gives a primitive that has normals and texture coordinates the tangents glTF asks an importer to compute.</summary>
internal static class GltfTangents
{
    private const int TangentOffset = 8;

    /// <summary>Writes each vertex its MikkTSpace tangent, splitting a vertex whose corners got different ones.</summary>
    /// <remarks>
    /// A split vertex's copies are appended, each a copy of its source's attributes and skin, and
    /// <paramref name="indices"/> is rewritten to name them: the vertices that were there keep their place.
    /// </remarks>
    /// <param name="fallback">The tangent of a corner none can be computed for, and of a vertex no triangle uses.</param>
    public static void Generate(ref float[] vertices, uint[] indices, ref float[]? jointsWeights, Vector4 fallback)
    {
        MikkTSpace.Generate(vertices, indices, out var corners, out var derived);

        var count = vertices.Length / GltfPrimitive.FloatsPerVertex;
        var assigned = new bool[count];
        var tangents = new List<Vector4>(count);
        var nextCopy = new List<int>(count);
        var sources = new List<int>();
        for (var v = 0; v < count; v++)
        {
            tangents.Add(fallback);
            nextCopy.Add(-1);
        }

        for (var corner = 0; corner < corners.Length; corner++)
        {
            var vertex = (int)indices[corner];
            var tangent = derived[corner] && IsDirection(corners[corner]) ? ToGltf(corners[corner]) : fallback;
            if (!assigned[vertex])
            {
                assigned[vertex] = true;
                tangents[vertex] = tangent;
                continue;
            }

            var copy = vertex;
            while (tangents[copy] != tangent)
            {
                if (nextCopy[copy] < 0)
                {
                    nextCopy[copy] = tangents.Count;
                    tangents.Add(tangent);
                    nextCopy.Add(-1);
                    sources.Add(vertex);
                }

                copy = nextCopy[copy];
            }

            indices[corner] = (uint)copy;
        }

        vertices = WithCopies(vertices, GltfPrimitive.FloatsPerVertex, sources);
        if (jointsWeights is not null) jointsWeights = WithCopies(jointsWeights, GltfPrimitive.SkinFloatsPerVertex, sources);

        for (var v = 0; v < tangents.Count; v++)
        {
            var at = v * GltfPrimitive.FloatsPerVertex + TangentOffset;
            vertices[at] = tangents[v].X;
            vertices[at + 1] = tangents[v].Y;
            vertices[at + 2] = tangents[v].Z;
            vertices[at + 3] = tangents[v].W;
        }
    }

    private static bool IsDirection(Vector4 tangent) =>
        float.IsFinite(tangent.X) && float.IsFinite(tangent.Y) && float.IsFinite(tangent.Z)
        && (tangent.X != 0f || tangent.Y != 0f || tangent.Z != 0f);

    // MikkTSpace's bitangent runs along increasing V. A glTF image's V runs down and its normal map's green up, so
    // glTF's bitangent, cross(normal, tangent) * w, runs along decreasing V: the sign is the other one.
    private static Vector4 ToGltf(Vector4 tangent) => new(tangent.X, tangent.Y, tangent.Z, -tangent.W);

    private static float[] WithCopies(float[] stream, int stride, List<int> sources)
    {
        if (sources.Count == 0) return stream;

        var extended = new float[stream.Length + sources.Count * stride];
        stream.CopyTo(extended, 0);
        for (var i = 0; i < sources.Count; i++)
        {
            stream.AsSpan(sources[i] * stride, stride).CopyTo(extended.AsSpan(stream.Length + i * stride, stride));
        }

        return extended;
    }
}
