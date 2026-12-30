using System.Numerics;

using Paradise.Assets.Documents;
using Paradise.Assets.Gltf;
using Paradise.Assets.Mesh;

using TUnit.Assertions.Enums;

namespace Paradise.Assets.Pipeline.Test;

/// <summary>What the optimization keeps of a cooked mesh, compared by whole vertices and corner order rather than by index.</summary>
public class MeshOptimizationTests
{
    private static readonly MeshOptimizationSettings s_all = new(true, true, true, null);

    private static MeshData Cook(byte[] glb) => GltfCook.Cook(GltfSceneReader.ReadGeometry(glb)).Mesh;

    private static MeshData Named(string fixture) => fixture == "rigid" ? Cook(OptimizableMeshes.RigidGlb()) : Cook(OptimizableMeshes.SkinnedGlb());

    private static IEnumerable<string> Sorted(MeshData mesh, int draw) => OptimizableMeshes.Triangles(mesh, draw).Order(StringComparer.Ordinal);

    [Test]
    [Arguments("rigid", true, true, true, null)]
    [Arguments("rigid", true, true, true, 1.05f)]
    [Arguments("rigid", true, false, false, null)]
    [Arguments("rigid", false, true, false, null)]
    [Arguments("rigid", false, false, true, null)]
    [Arguments("skinned", true, true, true, null)]
    [Arguments("skinned", true, true, true, 1.05f)]
    [Arguments("skinned", true, false, true, null)]
    [Arguments("skinned", false, true, false, null)]
    public async Task every_draw_keeps_its_triangles_and_its_identity(string fixture, bool deduplicate, bool vertexCache, bool vertexFetch, float? overdraw)
    {
        var mesh = Named(fixture);

        var optimized = MeshOptimization.Apply(mesh, new MeshOptimizationSettings(deduplicate, vertexCache, vertexFetch, overdraw));

        await Assert.That(optimized.Layout).IsEqualTo(mesh.Layout);
        await Assert.That(optimized.Skin).IsEqualTo(mesh.Skin);
        await Assert.That(optimized.Draws).IsEquivalentTo(mesh.Draws, CollectionOrdering.Matching);
        await Assert.That(optimized.BoundsMin).IsEqualTo(mesh.BoundsMin);
        await Assert.That(optimized.BoundsMax).IsEqualTo(mesh.BoundsMax);
        await Assert.That(optimized.Indices.All(index => index < (uint)optimized.VertexCount)).IsTrue();
        for (var draw = 0; draw < mesh.Draws.Count; draw++)
        {
            await Assert.That(Sorted(optimized, draw).SequenceEqual(Sorted(mesh, draw))).IsTrue();
            if (!vertexCache) await Assert.That(OptimizableMeshes.Triangles(optimized, draw).SequenceEqual(OptimizableMeshes.Triangles(mesh, draw))).IsTrue();
        }
    }

    [Test]
    public async Task equal_vertices_merge_and_a_hard_edge_or_a_uv_seam_keeps_its_own()
    {
        var mesh = Named("rigid");

        var optimized = MeshOptimization.Apply(mesh, s_all);

        // Six faces of four corners: the eight corners of the crate share positions, not normals or texture coordinates.
        await Assert.That(mesh.VertexCount).IsEqualTo(36 + 49);
        await Assert.That(optimized.VertexCount).IsEqualTo(24 + 49);
        await Assert.That(MeshOptimization.VertexCache(optimized).Transformed).IsLessThan(MeshOptimization.VertexCache(mesh).Transformed);
        await Assert.That(MeshOptimization.VertexCache(optimized).Triangles).IsEqualTo(12 + 72);
    }

    [Test]
    public async Task vertices_equal_but_for_their_influences_stay_apart()
    {
        var mesh = Named("skinned");

        var optimized = MeshOptimization.Apply(mesh, s_all);

        // The body's 7x7 grid with its middle row twice, once per half's weights, and the rigid helmet.
        await Assert.That(mesh.VertexCount).IsEqualTo(72 * 3 + 36);
        await Assert.That(optimized.VertexCount).IsEqualTo(49 + 7 + 24);
        await Assert.That(optimized.Draws[0].IsSkinned()).IsTrue();
        await Assert.That(optimized.Draws[1].IsSkinned()).IsFalse();
    }

    [Test]
    public async Task a_skinned_mesh_deforms_to_the_same_triangles_at_any_pose()
    {
        var mesh = Named("skinned");
        var optimized = MeshOptimization.Apply(mesh, s_all with { Overdraw = 1.05f });
        Matrix4x4[][] poses =
        [
            [Matrix4x4.Identity, Matrix4x4.Identity],
            [Matrix4x4.CreateRotationZ(0.7f), Matrix4x4.CreateRotationX(-1.1f) * Matrix4x4.CreateTranslation(0.2f, 1.5f, -0.3f)],
            [Matrix4x4.CreateScale(1.2f, 0.8f, 1f) * Matrix4x4.CreateRotationY(2f), Matrix4x4.CreateTranslation(0f, -2f, 1f)],
        ];

        foreach (var pose in poses)
        {
            await Assert.That(Deformed(optimized, pose).SequenceEqual(Deformed(mesh, pose))).IsTrue();
        }
    }

    [Test]
    public async Task the_runtime_splits_an_optimized_blob_into_the_same_draws()
    {
        var mesh = Named("rigid");
        var optimized = MeshOptimization.Apply(mesh, s_all);

        var before = Paradise.Runtime.Pbr.PbrMeshAssetType.Split("/a.mesh", MeshBlobFormat.Read(MeshBlobFormat.Write(mesh)));
        var after = Paradise.Runtime.Pbr.PbrMeshAssetType.Split("/a.mesh", MeshBlobFormat.Read(MeshBlobFormat.Write(optimized)));

        await Assert.That(after.Draws.Count).IsEqualTo(before.Draws.Count);
        for (var i = 0; i < after.Draws.Count; i++)
        {
            await Assert.That(after.Draws[i].MaterialSlot).IsEqualTo(before.Draws[i].MaterialSlot);
            await Assert.That(OptimizableMeshes.Triangles(after.Draws[i].Vertices, after.Draws[i].Indices, OptimizableMeshes.Static).Order(StringComparer.Ordinal)
                .SequenceEqual(OptimizableMeshes.Triangles(before.Draws[i].Vertices, before.Draws[i].Indices, OptimizableMeshes.Static).Order(StringComparer.Ordinal))).IsTrue();
        }
    }

    [Test]
    public async Task empty_and_malformed_draws_keep_their_place()
    {
        var terrain = OptimizableMeshes.Terrain(4);
        var trailing = (terrain.Vertices, terrain.Indices[..^1]);
        var mesh = OptimizableMeshes.Join(([], []), terrain, trailing, ([], []));

        var optimized = MeshOptimization.Apply(mesh, s_all with { Overdraw = 1.05f });

        await Assert.That(optimized.Draws).IsEquivalentTo(mesh.Draws, CollectionOrdering.Matching);
        await Assert.That(Sorted(optimized, 1).SequenceEqual(Sorted(mesh, 1))).IsTrue();
        // Two corners past the last triangle: no list of triangles to reorder, so it is as it was.
        await Assert.That(OptimizableMeshes.Triangles(optimized, 2).SequenceEqual(OptimizableMeshes.Triangles(mesh, 2))).IsTrue();
        await Assert.That(optimized.Indices.Length).IsEqualTo(mesh.Indices.Length);
        MeshBlobFormat.Read(MeshBlobFormat.Write(optimized));
    }

    [Test]
    public async Task an_empty_mesh_stays_as_the_cook_writes_it()
    {
        var empty = new MeshData(MeshVertexLayout.Static, [], [], [], Vector3.Zero, Vector3.Zero);

        await Assert.That(MeshBlobFormat.Write(MeshOptimization.Apply(empty, s_all))).IsEquivalentTo(MeshBlobFormat.Write(empty), CollectionOrdering.Matching);
    }

    [Test]
    public async Task unused_vertices_go_and_the_bounds_are_of_those_left()
    {
        var terrain = OptimizableMeshes.Terrain(2, bump: 0f);
        var stray = new float[OptimizableMeshes.Static];
        stray[1] = 100f;
        var mesh = OptimizableMeshes.Join(([.. terrain.Vertices, .. stray], terrain.Indices));
        await Assert.That(mesh.BoundsMax.Y).IsEqualTo(100f);

        var optimized = MeshOptimization.Apply(mesh, s_all);

        await Assert.That(optimized.VertexCount).IsEqualTo(9);
        await Assert.That(optimized.BoundsMax.Y).IsEqualTo(0f);
    }

    [Test]
    public async Task a_position_the_overdraw_step_cannot_sort_by_names_its_draw()
    {
        var terrain = OptimizableMeshes.Terrain(2);
        terrain.Vertices[1] = float.NaN;
        var mesh = OptimizableMeshes.Join(terrain);

        var error = await Assert.That(() => MeshOptimization.Apply(mesh, s_all with { Overdraw = 1.05f })).Throws<InvalidDataException>();
        await Assert.That(error!.Message).Contains("part 0");
        // The other steps never read a position as a number.
        await Assert.That(Sorted(MeshOptimization.Apply(mesh, s_all), 0).SequenceEqual(Sorted(mesh, 0))).IsTrue();
    }

    [Test]
    [Arguments("optimize = true", true, true, true, null)]
    [Arguments("optimize = true\nvertex_cache = false", true, false, true, null)]
    [Arguments("optimize = true\ndeduplicate = false\nvertex_fetch = false\noverdraw = 1.05", false, true, false, 1.05f)]
    [Arguments("optimize = true\noverdraw = 1", true, true, true, 1f)]
    public async Task settings_name_the_steps(string toml, bool deduplicate, bool vertexCache, bool vertexFetch, float? overdraw)
    {
        var settings = Settings(toml);

        await Assert.That(MeshImportSettings.Instance.Problem(settings)).IsNull();
        await Assert.That(MeshImportSettings.Instance.Optimization(settings)).IsEqualTo(new MeshOptimizationSettings(deduplicate, vertexCache, vertexFetch, overdraw));
    }

    [Test]
    public async Task without_the_switch_nothing_is_optimized()
    {
        await Assert.That(MeshImportSettings.Instance.Optimization(null)).IsNull();
        await Assert.That(MeshImportSettings.Instance.Optimization(Settings("optimize = false"))).IsNull();
        await Assert.That(MeshImportSettings.Instance.Problem(Settings("optimize = false"))).IsNull();
    }

    [Test]
    [Arguments("optimise = true", "'optimise'")]
    [Arguments("optimize = \"yes\"", "expected true or false")]
    [Arguments("optimize = true\nvertex_cache = 1", "expected true or false")]
    [Arguments("optimize = true\noverdraw = true", "1.05 is 5%")]
    [Arguments("optimize = true\noverdraw = 0.95", "1.05 is 5%")]
    [Arguments("optimize = true\noverdraw = 105", "1.05 is 5%")]
    [Arguments("optimize = true\noverdraw = nan", "1.05 is 5%")]
    [Arguments("overdraw = 1.05", "without optimize = true")]
    [Arguments("optimize = false\ndeduplicate = true", "without optimize = true")]
    [Arguments("optimize = true\nvertex_cache = false\noverdraw = 1.05", "vertex_cache = false")]
    [Arguments("optimize = true\ndeduplicate = false\nvertex_cache = false\nvertex_fetch = false", "turns every step off")]
    public async Task a_setting_that_would_not_do_what_it_says_is_a_problem(string toml, string names)
        => await Assert.That(MeshImportSettings.Instance.Problem(Settings(toml))).Contains(names);

    private static CanonicalTomlTable Settings(string toml)
        => SidecarMeta.Parse($"schema_version = 1\nguid = \"{Guid.NewGuid():D}\"\n\n[mesh]\n{toml}\n", "test.meta").Setting(MeshImportSettings.Domain)!;

    /// <summary>The skinned draws' triangles with every corner blended by <paramref name="palette"/>, as the vertex shader blends it.</summary>
    private static List<(Vector3, Vector3, Vector3, Vector3, Vector3, Vector3)> Deformed(MeshData mesh, Matrix4x4[] palette)
    {
        (Vector3 Position, Vector3 Normal) At(uint index)
        {
            var vertex = mesh.Vertices.AsSpan((int)index * mesh.FloatsPerVertex, mesh.FloatsPerVertex);
            var (position, normal) = (Vector3.Zero, Vector3.Zero);
            for (var j = 0; j < 4; j++)
            {
                var weight = vertex[16 + j];
                if (weight == 0f) continue;
                position += weight * Vector3.Transform(new Vector3(vertex), palette[(int)vertex[12 + j]]);
                normal += weight * Vector3.TransformNormal(new Vector3(vertex[3..]), palette[(int)vertex[12 + j]]);
            }

            return (position, normal);
        }

        var triangles = new List<(Vector3, Vector3, Vector3, Vector3, Vector3, Vector3)>();
        foreach (var draw in mesh.Draws.Where(draw => draw.IsSkinned()))
        {
            for (var i = draw.FirstIndex; i < draw.FirstIndex + draw.IndexCount; i += 3)
            {
                var (a, b, c) = (At(mesh.Indices[i]), At(mesh.Indices[i + 1]), At(mesh.Indices[i + 2]));
                triangles.Add((a.Position, b.Position, c.Position, a.Normal, b.Normal, c.Normal));
            }
        }

        return [.. triangles.OrderBy(triangle => triangle.ToString(), StringComparer.Ordinal)];
    }
}

file static class DrawExtensions
{
    public static bool IsSkinned(this MeshDrawData draw) => draw.SkinIndex >= 0;
}
