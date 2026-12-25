using System.Globalization;
using System.IO;
using System.Numerics;

namespace Paradise.Assets.Gltf.Test;

/// <summary>A mesh and the tangents the reference mikktspace.c gives each of its corners, written by <c>Fixtures/MikkTSpace/reference.c</c>.</summary>
internal sealed record MikkTSpaceFixture(float[] Positions, float[] Normals, float[] TexCoords, uint[] Indices, Vector4[] Tangents)
{
    public int VertexCount => Positions.Length / 3;

    /// <summary>The mesh in <see cref="GltfPrimitive"/>'s layout, its tangents zero.</summary>
    public float[] Vertices()
    {
        var vertices = new float[VertexCount * GltfPrimitive.FloatsPerVertex];
        for (var v = 0; v < VertexCount; v++)
        {
            var at = v * GltfPrimitive.FloatsPerVertex;
            Positions.AsSpan(v * 3, 3).CopyTo(vertices.AsSpan(at));
            Normals.AsSpan(v * 3, 3).CopyTo(vertices.AsSpan(at + 3));
            TexCoords.AsSpan(v * 2, 2).CopyTo(vertices.AsSpan(at + 6));
        }

        return vertices;
    }

    public static MikkTSpaceFixture Load(string name)
    {
        using var stream = typeof(MikkTSpaceFixture).Assembly.GetManifestResourceStream($"MikkTSpace/{name}")
            ?? throw new FileNotFoundException($"No MikkTSpace fixture named '{name}'.");
        using var reader = new StreamReader(stream);

        var vertexCount = Count(reader, "vertices");
        var positions = new float[vertexCount * 3];
        var normals = new float[vertexCount * 3];
        var texCoords = new float[vertexCount * 2];
        for (var v = 0; v < vertexCount; v++)
        {
            var floats = Floats(reader);
            floats.AsSpan(0, 3).CopyTo(positions.AsSpan(v * 3));
            floats.AsSpan(3, 3).CopyTo(normals.AsSpan(v * 3));
            floats.AsSpan(6, 2).CopyTo(texCoords.AsSpan(v * 2));
        }

        var indices = new uint[Count(reader, "indices")];
        for (var i = 0; i < indices.Length; i += 3)
        {
            var triangle = reader.ReadLine()!.Split(' ');
            for (var c = 0; c < 3; c++) indices[i + c] = uint.Parse(triangle[c], CultureInfo.InvariantCulture);
        }

        var tangents = new Vector4[Count(reader, "tangents")];
        for (var corner = 0; corner < tangents.Length; corner++)
        {
            var floats = Floats(reader);
            tangents[corner] = new Vector4(floats[0], floats[1], floats[2], floats[3]);
        }

        return new MikkTSpaceFixture(positions, normals, texCoords, indices, tangents);
    }

    private static int Count(StreamReader reader, string section)
    {
        var header = reader.ReadLine()!.Split(' ');
        if (header[0] != section) throw new InvalidDataException($"Expected '{section}', found '{header[0]}'.");
        return int.Parse(header[1], CultureInfo.InvariantCulture);
    }

    private static float[] Floats(StreamReader reader) =>
        Array.ConvertAll(reader.ReadLine()!.Split(' '), bits => BitConverter.UInt32BitsToSingle(Convert.ToUInt32(bits, 16)));
}
