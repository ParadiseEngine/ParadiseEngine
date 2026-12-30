using System.Numerics;
using System.Runtime.InteropServices;

using Paradise.Assets.Gltf.Test;
using Paradise.Assets.Mesh;

namespace Paradise.Assets.Pipeline.Test;

/// <summary>Meshes with something for the optimizer to do, from arithmetic that rounds the same on every host.</summary>
internal static class OptimizableMeshes
{
    public const int Static = MeshBlob.StaticFloatsPerVertex;
    public const int Skinned = MeshBlob.SkinnedFloatsPerVertex;

    /// <summary>A bumpy square of <paramref name="cells"/>² quads in the static layout, with its triangles shuffled; flat with <paramref name="bump"/> 0.</summary>
    public static (float[] Vertices, uint[] Indices) Terrain(int cells, float bump = 0.13f)
    {
        var side = cells + 1;
        var vertices = new float[side * side * Static];
        for (var z = 0; z < side; z++)
        {
            for (var x = 0; x < side; x++)
            {
                var at = vertices.AsSpan((z * side + x) * Static);
                at[0] = x * 0.3f;
                at[1] = bump * ((x * 7 + z * 5 + x * z) % 6);
                at[2] = z * 0.3f;
                at[4] = 1f;
                at[6] = x / (float)cells;
                at[7] = z / (float)cells;
                at[8] = 1f;
                at[11] = 1f;
            }
        }

        var indices = new uint[cells * cells * 6];
        var next = 0;
        for (var z = 0; z < cells; z++)
        {
            for (var x = 0; x < cells; x++)
            {
                var corner = (uint)(z * side + x);
                uint[] quad = [corner, corner + (uint)side, corner + 1, corner + 1, corner + (uint)side, corner + (uint)side + 1];
                quad.CopyTo(indices, next);
                next += 6;
            }
        }

        Shuffle(indices);
        return (vertices, indices);
    }

    /// <summary>Every corner its own vertex, as an exporter without an index buffer writes it.</summary>
    public static (float[] Vertices, uint[] Indices) Unindexed((float[] Vertices, uint[] Indices) mesh, int stride)
    {
        var vertices = new float[mesh.Indices.Length * stride];
        for (var i = 0; i < mesh.Indices.Length; i++) mesh.Vertices.AsSpan((int)mesh.Indices[i] * stride, stride).CopyTo(vertices.AsSpan(i * stride));
        return (vertices, [.. Enumerable.Range(0, mesh.Indices.Length).Select(i => (uint)i)]);
    }

    /// <summary>A static mesh of several draws, each with its own vertices, as the cook writes one.</summary>
    public static MeshData Join(params (float[] Vertices, uint[] Indices)[] draws)
    {
        var vertices = new List<float>();
        var indices = new List<uint>();
        var records = new List<MeshDrawData>();
        foreach (var draw in draws)
        {
            var first = (uint)(vertices.Count / Static);
            records.Add(new MeshDrawData((uint)indices.Count, (uint)draw.Indices.Length, records.Count, -1, -1, $"part {records.Count}"));
            vertices.AddRange(draw.Vertices);
            indices.AddRange(draw.Indices.Select(index => first + index));
        }

        var positions = Enumerable.Range(0, vertices.Count / Static).Select(v => new Vector3(vertices[v * Static], vertices[v * Static + 1], vertices[v * Static + 2])).ToList();
        return new MeshData(
            MeshVertexLayout.Static, [.. vertices], [.. indices], records,
            positions.Aggregate(new Vector3(float.PositiveInfinity), Vector3.Min), positions.Aggregate(new Vector3(float.NegativeInfinity), Vector3.Max));
    }

    /// <summary>Each triangle of a draw as its three whole vertices, corner for corner, in the draw's order.</summary>
    public static List<string> Triangles(MeshData mesh, int draw)
    {
        var record = mesh.Draws[draw];
        return Triangles(mesh.Vertices, mesh.Indices.AsSpan((int)record.FirstIndex, (int)record.IndexCount), mesh.FloatsPerVertex);
    }

    public static List<string> Triangles(float[] vertices, ReadOnlySpan<uint> indices, int stride)
    {
        var triangles = new List<string>();
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var corners = new string[3];
            for (var c = 0; c < 3; c++) corners[c] = Convert.ToHexString(MemoryMarshal.AsBytes(vertices.AsSpan((int)indices[i + c] * stride, stride)));
            triangles.Add(string.Join('|', corners));
        }

        return triangles;
    }

    /// <summary>A crate as an unindexed exporter writes it (a hard edge and a UV seam at every edge), and a shuffled terrain of another material, under a moved node.</summary>
    public static byte[] RigidGlb()
    {
        var b = new GlbTestBuilder();
        var red = b.AddMaterial(new System.Text.Json.Nodes.JsonObject { ["name"] = "Red" });
        var blue = b.AddMaterial(new System.Text.Json.Nodes.JsonObject { ["name"] = "Blue" });
        var crate = Crate();
        var terrain = Terrain(6);
        var mesh = b.AddMesh(Primitive(b, crate, red, Static), Primitive(b, terrain, blue, Static));
        b.SetSceneRoots(b.AddNode(mesh: mesh, translation: [2f, 0f, 0f], name: "Props"));
        return b.Build();
    }

    /// <summary>A body skinned to two joints, whose vertices at the seam differ in nothing but their influences, and a rigid helmet in the same file.</summary>
    public static byte[] SkinnedGlb()
    {
        var b = new GlbTestBuilder();
        var skin = b.AddMaterial(new System.Text.Json.Nodes.JsonObject { ["name"] = "Skin" });
        var steel = b.AddMaterial(new System.Text.Json.Nodes.JsonObject { ["name"] = "Steel" });
        var body = b.AddNode(mesh: b.AddMesh(Primitive(b, Body(), skin, Skinned)), skin: 0, name: "Body");
        var hip = b.AddNode(translation: [0f, 1f, 0f], name: "hip", children: [2]);
        b.AddNode(translation: [0f, 0.5f, 0f], name: "knee");
        var helmet = b.AddNode(mesh: b.AddMesh(Primitive(b, Crate(), steel, Static)), translation: [0f, 4f, 0f], name: "Helmet");
        float[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        b.AddSkin([hip, 2], b.AddFloatAccessor([.. identity, .. identity], "MAT4"), name: "rig");
        var times = b.AddFloatAccessor([0f, 1f], "SCALAR");
        b.AddAnimation("Sway", (hip, "translation", times, b.AddFloatAccessor([0f, 1f, 0f, 0f, 2f, 0f], "VEC3"), null));
        b.SetSceneRoots(body, hip, helmet);
        return b.Build();
    }

    /// <summary>Two halves of a terrain, unindexed: along the middle row the halves meet in vertices equal but for their weights.</summary>
    private static (float[] Vertices, uint[] Indices) Body()
    {
        const int cells = 6;
        var (vertices, indices) = Unindexed(Terrain(cells), Static);
        var body = new float[indices.Length * Skinned];
        for (var v = 0; v < indices.Length; v++)
        {
            vertices.AsSpan(v * Static, Static).CopyTo(body.AsSpan(v * Skinned));
            var triangle = v / 3 * 3;
            var upper = Enumerable.Range(triangle, 3).Sum(corner => vertices[corner * Static + 2]) / 3 > cells * 0.3f / 2;
            var influences = body.AsSpan(v * Skinned + Static);
            influences[1] = 1f;
            influences[4] = upper ? 0.25f : 0.75f;
            influences[5] = upper ? 0.75f : 0.25f;
        }

        return (body, indices);
    }

    private static (float[] Vertices, uint[] Indices) Crate()
    {
        var vertices = new List<float>();
        for (var face = 0; face < 6; face++)
        {
            var normal = new Vector3(face / 2 == 0 ? 1 : 0, face / 2 == 1 ? 1 : 0, face / 2 == 2 ? 1 : 0) * (face % 2 == 0 ? 1 : -1);
            var right = new Vector3(normal.Y, normal.Z, normal.X);
            var up = Vector3.Cross(normal, right);
            foreach (var (u, v) in new[] { (0, 0), (1, 0), (1, 1), (0, 0), (1, 1), (0, 1) })
            {
                var position = normal + right * (u * 2 - 1) + up * (v * 2 - 1);
                vertices.AddRange([position.X, position.Y, position.Z, normal.X, normal.Y, normal.Z, u, v, right.X, right.Y, right.Z, 1f]);
            }
        }

        return ([.. vertices], [.. Enumerable.Range(0, 36).Select(i => (uint)i)]);
    }

    private static System.Text.Json.Nodes.JsonObject Primitive(GlbTestBuilder b, (float[] Vertices, uint[] Indices) mesh, int material, int stride)
    {
        float[] Attribute(int offset, int floats) =>
            [.. Enumerable.Range(0, mesh.Vertices.Length / stride).SelectMany(v => mesh.Vertices.AsSpan(v * stride + offset, floats).ToArray())];

        int? joints = null, weights = null;
        if (stride == Skinned)
        {
            joints = b.AddAccessor(b.AddBufferView(Attribute(12, 4).Select(joint => (byte)joint).ToArray()), GlbTestBuilder.UByte, "VEC4", mesh.Vertices.Length / stride);
            weights = b.AddFloatAccessor(Attribute(16, 4), "VEC4");
        }

        return GlbTestBuilder.Primitive(
            b.AddFloatAccessor(Attribute(0, 3), "VEC3"), b.AddFloatAccessor(Attribute(3, 3), "VEC3"), b.AddFloatAccessor(Attribute(6, 2), "VEC2"),
            b.AddFloatAccessor(Attribute(8, 4), "VEC4"), b.AddIndexAccessor(mesh.Indices), material, joints: joints, weights: weights);
    }

    private static void Shuffle(uint[] indices)
    {
        var state = 12345u;
        for (var triangle = indices.Length / 3 - 1; triangle > 0; triangle--)
        {
            state = state * 1664525u + 1013904223u;
            var other = (int)((state >> 8) % (uint)(triangle + 1));
            for (var corner = 0; corner < 3; corner++)
            {
                (indices[triangle * 3 + corner], indices[other * 3 + corner]) = (indices[other * 3 + corner], indices[triangle * 3 + corner]);
            }
        }
    }
}
