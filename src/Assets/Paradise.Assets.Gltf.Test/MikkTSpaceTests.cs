using System.Linq;
using System.Numerics;

namespace Paradise.Assets.Gltf.Test;

/// <summary>The port against the reference mikktspace.c, whose tangents for each fixture's corners are in the fixture.</summary>
public class MikkTSpaceTests
{
    // The port repeats the reference's arithmetic, so on the machine that wrote the fixtures it agrees bit for bit.
    // The angle that weights a triangle is an acos of the platform's C library, which may round another way elsewhere.
    private const float Tolerance = 1e-6f;

    public static IEnumerable<string> Fixtures() =>
        typeof(MikkTSpaceTests).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("MikkTSpace/", StringComparison.Ordinal))
            .Select(name => name["MikkTSpace/".Length..])
            .Order(StringComparer.Ordinal);

    [Test]
    [MethodDataSource(nameof(Fixtures))]
    public async Task tangents_are_the_references(string fixture)
    {
        var mesh = MikkTSpaceFixture.Load(fixture);

        MikkTSpace.Generate(mesh.Vertices(), mesh.Indices, out var tangents, out _);

        await Assert.That(tangents.Length).IsEqualTo(mesh.Tangents.Length);
        var worst = 0f;
        var differentSigns = 0;
        for (var corner = 0; corner < tangents.Length; corner++)
        {
            var difference = Vector4.Abs(tangents[corner] - mesh.Tangents[corner]);
            worst = MathF.Max(worst, MathF.Max(difference.X, MathF.Max(difference.Y, difference.Z)));
            if (tangents[corner].W != mesh.Tangents[corner].W) differentSigns++;
        }

        await Assert.That(differentSigns).IsEqualTo(0);
        await Assert.That(worst).IsLessThanOrEqualTo(Tolerance);
    }

    [Test]
    public async Task the_fixtures_are_a_quad_a_seamed_sphere_a_mirror_and_degenerate_triangles()
    {
        await Assert.That(Fixtures()).IsEquivalentTo(new[] { "degenerate", "mirrored", "quad", "sphere" });

        // A sphere whose tangents turn with it, and a mirror whose halves have either handedness.
        var sphere = MikkTSpaceFixture.Load("sphere");
        await Assert.That(sphere.Tangents.Distinct().Count()).IsGreaterThan(sphere.VertexCount / 2);
        var mirrored = MikkTSpaceFixture.Load("mirrored");
        await Assert.That(mirrored.Tangents.Select(t => t.W).Distinct().Order()).IsEquivalentTo(new[] { -1f, 1f });
    }

    [Test]
    public async Task a_corner_without_a_triangle_to_derive_from_says_so()
    {
        var mesh = MikkTSpaceFixture.Load("degenerate");

        MikkTSpace.Generate(mesh.Vertices(), mesh.Indices, out var tangents, out var derived);

        // The quad's corners, and those of the triangle that repeats a position beside it, where it shares the quad's.
        await Assert.That(derived.Take(8).All(d => d)).IsTrue();
        // Its third corner, the corner outside the quad of the triangle with no area in the texture, and the triangle apart.
        bool[] none = [derived[8], derived[11], derived[12], derived[13], derived[14]];
        await Assert.That(none.Any(d => d)).IsFalse();
        await Assert.That(tangents[8]).IsEqualTo(new Vector4(1, 0, 0, -1));
        await Assert.That(tangents[0]).IsEqualTo(new Vector4(0, 1, 0, -1));
    }

    [Test]
    public async Task no_triangles_give_no_tangents()
    {
        MikkTSpace.Generate(new float[GltfPrimitive.FloatsPerVertex], [0, 0], out var tangents, out var derived);

        await Assert.That(tangents).IsEmpty();
        await Assert.That(derived).IsEmpty();
    }

    /// <summary>The reference recurses once per triangle around a vertex, where the port walks them on a stack of its own.</summary>
    [Test]
    public async Task a_fan_of_many_triangles_shares_one_tangent_at_its_centre()
    {
        const int Segments = 2_000;
        var vertices = new float[(Segments + 1) * GltfPrimitive.FloatsPerVertex];
        var indices = new uint[Segments * 3];
        void Vertex(int v, float x, float z)
        {
            var at = v * GltfPrimitive.FloatsPerVertex;
            (vertices[at], vertices[at + 2]) = (x, z);
            vertices[at + 4] = 1f;
            (vertices[at + 6], vertices[at + 7]) = (x * 0.5f + 0.5f, z * 0.5f + 0.5f);
        }

        Vertex(0, 0f, 0f);
        for (var s = 0; s < Segments; s++)
        {
            var (sin, cos) = MathF.SinCos(s * MathF.Tau / Segments);
            Vertex(s + 1, cos, sin);
            (indices[s * 3], indices[s * 3 + 1], indices[s * 3 + 2]) = (0u, (uint)((s + 1) % Segments + 1), (uint)(s + 1));
        }

        MikkTSpace.Generate(vertices, indices, out var tangents, out var derived);

        await Assert.That(derived.All(d => d)).IsTrue();
        await Assert.That(tangents.Where((_, corner) => corner % 3 == 0).Distinct().Count()).IsEqualTo(1);
        var centre = new Vector3(tangents[0].X, tangents[0].Y, tangents[0].Z);
        await Assert.That(Vector3.Distance(centre, Vector3.UnitX)).IsLessThan(1e-4f);
        // V runs along +Z and cross(+Y, +X) along -Z.
        await Assert.That(tangents[0].W).IsEqualTo(-1f);
    }
}
