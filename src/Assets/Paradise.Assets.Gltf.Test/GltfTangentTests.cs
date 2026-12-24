using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using TUnit.Assertions.Enums;

namespace Paradise.Assets.Gltf.Test;

/// <summary>Where the reader computes tangents a glTF lacks, what it leaves alone, and that a split vertex's copies carry its other attributes.</summary>
public class GltfTangentTests
{
    private const int F = GltfPrimitive.FloatsPerVertex;

    public enum Shading
    {
        Plain,
        NormalMap,
        ClearcoatNormalMap,
        Anisotropy,
    }

    private static JsonObject Material(GlbTestBuilder b, Shading shading)
    {
        JsonObject Texture() => new() { ["index"] = b.AddTexture(b.AddImage([1, 2, 3, 4])) };
        return shading switch
        {
            Shading.NormalMap => new JsonObject { ["normalTexture"] = Texture() },
            Shading.ClearcoatNormalMap => new JsonObject
            {
                ["extensions"] = new JsonObject
                {
                    ["KHR_materials_clearcoat"] = new JsonObject { ["clearcoatFactor"] = 1, ["clearcoatNormalTexture"] = Texture() },
                },
            },
            Shading.Anisotropy => new JsonObject
            {
                ["extensions"] = new JsonObject { ["KHR_materials_anisotropy"] = new JsonObject { ["anisotropyStrength"] = 0.5 } },
            },
            _ => new JsonObject(),
        };
    }

    private static GltfPrimitive Read(
        MikkTSpaceFixture mesh, Shading shading, bool normals = true, bool texCoords = true, bool skinned = false, float[]? tangents = null)
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor(mesh.Positions, "VEC3");
        int? normal = normals ? b.AddFloatAccessor(mesh.Normals, "VEC3") : null;
        int? uv = texCoords ? b.AddFloatAccessor(mesh.TexCoords, "VEC2") : null;
        int? tangent = tangents is null ? null : b.AddFloatAccessor(tangents, "VEC4");
        var indices = b.AddIndexAccessor(mesh.Indices);
        int? joints = null;
        int? weights = null;
        if (skinned)
        {
            joints = b.AddAccessor(b.AddBufferView(SkinOf(mesh).Joints), GlbTestBuilder.UByte, "VEC4", mesh.VertexCount);
            weights = b.AddFloatAccessor(SkinOf(mesh).Weights, "VEC4");
        }

        var primitive = GlbTestBuilder.Primitive(position, normal, uv, tangent, indices, b.AddMaterial(Material(b, shading)), joints: joints, weights: weights);
        b.SetSceneRoots(b.AddNode(mesh: b.AddMesh(primitive)));
        return GltfSceneReader.ReadGeometry(b.Build()).Meshes[0].Primitives[0];
    }

    /// <summary>A skin that tells every vertex from every other: joint v and v + 1, weighted by v.</summary>
    private static (byte[] Joints, float[] Weights) SkinOf(MikkTSpaceFixture mesh)
    {
        var joints = new byte[mesh.VertexCount * 4];
        var weights = new float[mesh.VertexCount * 4];
        for (var v = 0; v < mesh.VertexCount; v++)
        {
            (joints[v * 4], joints[v * 4 + 1]) = ((byte)v, (byte)(v + 1));
            (weights[v * 4], weights[v * 4 + 1]) = (1f / (v + 2), 1f - 1f / (v + 2));
        }

        return (joints, weights);
    }

    private static Vector4 Tangent(GltfPrimitive primitive, uint vertex) =>
        new(primitive.Vertices.AsSpan((int)vertex * F + 8, 4));

    /// <summary>glTF's sign is the other one than the reference's, whose bitangent runs along increasing V: a glTF image's V runs down.</summary>
    private static Vector4 Expected(MikkTSpaceFixture mesh, int corner) =>
        mesh.Tangents[corner] with { W = -mesh.Tangents[corner].W };

    [Test]
    [Arguments("quad", 4)]
    [Arguments("sphere", 91)]
    [Arguments("mirrored", 8)]
    public async Task a_normal_mapped_primitive_without_tangents_gets_the_references(string fixture, int vertexCount)
    {
        var mesh = MikkTSpaceFixture.Load(fixture);

        var primitive = Read(mesh, Shading.NormalMap);

        await Assert.That(primitive.HasTangents).IsFalse();
        await Assert.That(primitive.HasGeneratedTangents).IsTrue();
        await Assert.That(primitive.VertexCount).IsEqualTo(vertexCount);
        await Assert.That(primitive.Indices.Length).IsEqualTo(mesh.Indices.Length);
        var worst = 0f;
        for (var corner = 0; corner < primitive.Indices.Length; corner++)
        {
            worst = MathF.Max(worst, (Tangent(primitive, primitive.Indices[corner]) - Expected(mesh, corner)).Length());
        }

        await Assert.That(worst).IsLessThanOrEqualTo(2e-6f);
    }

    [Test]
    public async Task an_upright_quad_gets_the_tangent_an_exporter_writes()
    {
        var primitive = Read(MikkTSpaceFixture.Load("quad"), Shading.NormalMap);

        // U runs along +X and the image's up, decreasing V, along +Y, which is cross(+Z, +X): the sign is +1.
        for (var v = 0u; v < 4; v++) await Assert.That(Tangent(primitive, v)).IsEqualTo(new Vector4(1, 0, 0, 1));
        await Assert.That(primitive.Indices).IsEquivalentTo(new uint[] { 0, 1, 2, 0, 2, 3 }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("sphere")]
    [Arguments("mirrored")]
    [Arguments("degenerate")]
    public async Task a_split_vertex_copies_its_position_normal_texture_coordinate_and_skin(string fixture)
    {
        var mesh = MikkTSpaceFixture.Load(fixture);
        var (joints, weights) = SkinOf(mesh);

        var primitive = Read(mesh, Shading.NormalMap, skinned: true);

        // The vertices the glTF has keep their place and all but their tangent.
        var source = mesh.Vertices();
        for (var v = 0; v < mesh.VertexCount; v++)
        {
            await Assert.That(primitive.Vertices.AsSpan(v * F, 8).SequenceEqual(source.AsSpan(v * F, 8))).IsTrue();
        }

        await Assert.That(primitive.JointsWeights!.Length).IsEqualTo(primitive.VertexCount * GltfPrimitive.SkinFloatsPerVertex);
        var mismatches = 0;
        for (var corner = 0; corner < mesh.Indices.Length; corner++)
        {
            var was = (int)mesh.Indices[corner];
            var now = (int)primitive.Indices[corner];
            if (now != was && now < mesh.VertexCount) mismatches++;
            if (!primitive.Vertices.AsSpan(now * F, 8).SequenceEqual(source.AsSpan(was * F, 8))) mismatches++;

            var skin = primitive.JointsWeights.AsSpan(now * GltfPrimitive.SkinFloatsPerVertex, GltfPrimitive.SkinFloatsPerVertex);
            for (var j = 0; j < 4; j++)
            {
                if (skin[j] != joints[was * 4 + j] || skin[4 + j] != weights[was * 4 + j]) mismatches++;
            }
        }

        await Assert.That(mismatches).IsEqualTo(0);
        // No vertex is there twice with one tangent, and none is left over.
        var distinct = Enumerable.Range(0, primitive.VertexCount)
            .Select(v => string.Join(' ', primitive.Vertices.AsSpan(v * F, F).ToArray().Select(BitConverter.SingleToUInt32Bits)) + '|'
                + string.Join(' ', primitive.JointsWeights.AsSpan(v * GltfPrimitive.SkinFloatsPerVertex, GltfPrimitive.SkinFloatsPerVertex).ToArray()))
            .Distinct().Count();
        await Assert.That(distinct).IsEqualTo(primitive.VertexCount);
        var copies = Enumerable.Range(mesh.VertexCount, primitive.VertexCount - mesh.VertexCount).Select(v => (uint)v);
        await Assert.That(copies.Except(primitive.Indices)).IsEmpty();
    }

    [Test]
    public async Task a_mirrored_texture_splits_the_shared_edge_into_either_handedness()
    {
        var mesh = MikkTSpaceFixture.Load("mirrored");

        var primitive = Read(mesh, Shading.NormalMap);

        // Vertices 2 and 3 are the shared edge: the left quad keeps them, the right quad gets their copies.
        await Assert.That(primitive.VertexCount).IsEqualTo(6 + 2);
        await Assert.That(primitive.Indices).IsEquivalentTo(new uint[] { 0, 1, 3, 0, 3, 2, 6, 7, 5, 6, 5, 4 }, CollectionOrdering.Matching);
        await Assert.That(Tangent(primitive, 2)).IsEqualTo(new Vector4(-1, 0, 0, -1));
        await Assert.That(Tangent(primitive, 6)).IsEqualTo(new Vector4(1, 0, 0, 1));
        await Assert.That(primitive.Vertices.AsSpan(6 * F, 8).SequenceEqual(primitive.Vertices.AsSpan(2 * F, 8))).IsTrue();
        await Assert.That(primitive.Vertices.AsSpan(7 * F, 8).SequenceEqual(primitive.Vertices.AsSpan(3 * F, 8))).IsTrue();
    }

    [Test]
    [Arguments("quad")]
    [Arguments("sphere")]
    [Arguments("mirrored")]
    public async Task a_primitive_that_has_tangents_is_read_as_it_was(string fixture)
    {
        var mesh = MikkTSpaceFixture.Load(fixture);
        // Tangents no generator would write, one to a vertex.
        var tangents = new float[mesh.VertexCount * 4];
        for (var v = 0; v < mesh.VertexCount; v++)
        {
            (tangents[v * 4], tangents[v * 4 + 1], tangents[v * 4 + 2], tangents[v * 4 + 3]) = (0.6f, 0f, 0.8f, v % 2 == 0 ? 1f : -1f);
        }

        var expected = mesh.Vertices();
        for (var v = 0; v < mesh.VertexCount; v++) tangents.AsSpan(v * 4, 4).CopyTo(expected.AsSpan(v * F + 8));

        foreach (var shading in Enum.GetValues<Shading>())
        {
            var primitive = Read(mesh, shading, skinned: true, tangents: tangents);

            await Assert.That(primitive.HasTangents).IsTrue();
            await Assert.That(primitive.HasGeneratedTangents).IsFalse();
            await Assert.That(primitive.Vertices.AsSpan().SequenceEqual(expected)).IsTrue();
            await Assert.That(primitive.Indices.AsSpan().SequenceEqual(mesh.Indices)).IsTrue();
            await Assert.That(primitive.JointsWeights!.Length).IsEqualTo(mesh.VertexCount * GltfPrimitive.SkinFloatsPerVertex);
        }
    }

    [Test]
    [Arguments(Shading.Plain, false)]
    [Arguments(Shading.NormalMap, true)]
    [Arguments(Shading.ClearcoatNormalMap, true)]
    [Arguments(Shading.Anisotropy, true)]
    public async Task tangents_are_computed_for_a_material_that_shades_in_the_tangent_frame(Shading shading, bool generated)
    {
        var mesh = MikkTSpaceFixture.Load("mirrored");

        var primitive = Read(mesh, shading);

        await Assert.That(primitive.HasGeneratedTangents).IsEqualTo(generated);
        await Assert.That(primitive.VertexCount).IsEqualTo(generated ? 8 : 6);
        await Assert.That(Tangent(primitive, 0)).IsEqualTo(generated ? new Vector4(-1, 0, 0, -1) : new Vector4(1, 0, 0, 1));
        if (!generated) await Assert.That(primitive.Indices.AsSpan().SequenceEqual(mesh.Indices)).IsTrue();
    }

    /// <summary>glTF has a primitive without normals flat shaded, a normal to a face, which the reader does not make: it keeps the default normal and tangent.</summary>
    [Test]
    [Arguments(Shading.NormalMap, false, true, 1f)]
    [Arguments(Shading.NormalMap, true, false, 1f)]
    [Arguments(Shading.Anisotropy, false, true, 0f)]
    [Arguments(Shading.Anisotropy, true, false, 0f)]
    public async Task a_flat_shaded_primitive_or_one_without_texture_coordinates_keeps_the_default_tangent(
        Shading shading, bool normals, bool texCoords, float tangentX)
    {
        var mesh = MikkTSpaceFixture.Load("mirrored");

        var primitive = Read(mesh, shading, normals, texCoords);

        await Assert.That(primitive.HasGeneratedTangents).IsFalse();
        await Assert.That(primitive.VertexCount).IsEqualTo(mesh.VertexCount);
        await Assert.That(primitive.Indices.AsSpan().SequenceEqual(mesh.Indices)).IsTrue();
        for (var v = 0u; v < primitive.VertexCount; v++)
        {
            await Assert.That(Tangent(primitive, v)).IsEqualTo(new Vector4(tangentX, 0, 0, 1));
        }
    }

    /// <summary>Where no tangent can be computed the default stays: +X beside a normal map, none for an anisotropic surface, which then draws isotropic.</summary>
    [Test]
    [Arguments(Shading.NormalMap, 1f)]
    [Arguments(Shading.Anisotropy, 0f)]
    public async Task a_corner_no_tangent_can_be_computed_for_keeps_the_default(Shading shading, float tangentX)
    {
        var mesh = MikkTSpaceFixture.Load("degenerate");

        var primitive = Read(mesh, shading);

        await Assert.That(primitive.HasGeneratedTangents).IsTrue();
        // The quad, whose U runs along +Y and V along +X.
        await Assert.That(Tangent(primitive, primitive.Indices[0])).IsEqualTo(new Vector4(0, 1, 0, 1));
        // The far corner of the triangle that repeats a position, and the triangle that touches nothing else.
        foreach (var corner in new[] { 8, 12, 13, 14 })
        {
            await Assert.That(Tangent(primitive, primitive.Indices[corner])).IsEqualTo(new Vector4(tangentX, 0, 0, 1));
        }
    }

    /// <summary>A caller that reads what a GLB holds and not its vertices, such as the check for authored parts, does not pay for tangents.</summary>
    [Test]
    public async Task a_read_that_asks_for_no_tangents_leaves_the_defaults()
    {
        var mesh = MikkTSpaceFixture.Load("mirrored");
        var b = new GlbTestBuilder();
        var primitive = GlbTestBuilder.Primitive(
            b.AddFloatAccessor(mesh.Positions, "VEC3"),
            b.AddFloatAccessor(mesh.Normals, "VEC3"),
            b.AddFloatAccessor(mesh.TexCoords, "VEC2"),
            indices: b.AddIndexAccessor(mesh.Indices),
            material: b.AddMaterial(Material(b, Shading.NormalMap)));
        b.SetSceneRoots(b.AddNode(mesh: b.AddMesh(primitive)));
        var glb = b.Build();

        var read = GltfSceneReader.ReadGeometry(glb, generateTangents: false).Meshes[0].Primitives[0];

        await Assert.That(read.HasGeneratedTangents).IsFalse();
        await Assert.That(read.VertexCount).IsEqualTo(mesh.VertexCount);
        await Assert.That(read.Indices.AsSpan().SequenceEqual(mesh.Indices)).IsTrue();
        for (var v = 0u; v < read.VertexCount; v++) await Assert.That(Tangent(read, v)).IsEqualTo(new Vector4(1, 0, 0, 1));
        await Assert.That(GltfSceneReader.ReadGeometry(glb, generateTangents: true).Meshes[0].Primitives[0].HasGeneratedTangents).IsTrue();
    }

    [Test]
    public async Task a_primitive_without_indices_gets_tangents_too()
    {
        var mesh = MikkTSpaceFixture.Load("mirrored");
        var b = new GlbTestBuilder();
        float[] Unindexed(float[] stream, int stride) =>
            mesh.Indices.SelectMany(i => stream.AsSpan((int)i * stride, stride).ToArray()).ToArray();
        var primitive = GlbTestBuilder.Primitive(
            b.AddFloatAccessor(Unindexed(mesh.Positions, 3), "VEC3"),
            b.AddFloatAccessor(Unindexed(mesh.Normals, 3), "VEC3"),
            b.AddFloatAccessor(Unindexed(mesh.TexCoords, 2), "VEC2"),
            material: b.AddMaterial(Material(b, Shading.NormalMap)));
        b.SetSceneRoots(b.AddNode(mesh: b.AddMesh(primitive)));

        var read = GltfSceneReader.ReadGeometry(b.Build()).Meshes[0].Primitives[0];

        await Assert.That(read.VertexCount).IsEqualTo(12);
        await Assert.That(read.Indices).IsEquivalentTo(Enumerable.Range(0, 12).Select(i => (uint)i), CollectionOrdering.Matching);
        for (var corner = 0; corner < 12; corner++)
        {
            await Assert.That(Tangent(read, (uint)corner)).IsEqualTo(Expected(mesh, corner));
        }
    }
}
