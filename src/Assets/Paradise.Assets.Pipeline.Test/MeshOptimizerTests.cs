using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Paradise.Assets.Pipeline.Test;

/// <summary>Calls every function bound of meshoptimizer on this host; CI runs these on Linux x64 and Windows x64, and on macOS arm64 before a release.</summary>
public class MeshOptimizerTests
{
    private const int Stride = OptimizableMeshes.Static;

    [Test]
    public async Task the_library_loads_on_this_host()
    {
        await Assert.That(MeshOptimizer.Problem).IsNull();
        await Assert.That(MeshOptimizer.Version).IsEqualTo("1.3");
    }

    [Test]
    public async Task every_shipped_library_is_the_one_its_manifest_records()
    {
        // The identity in the build's reuse key is the manifest's, so a library replaced without it would go unnoticed.
        using var stream = typeof(MeshOptimizer).Assembly.GetManifestResourceStream("meshoptimizer.manifest.json")!;
        using var manifest = JsonDocument.Parse(stream);
        foreach (var library in manifest.RootElement.GetProperty("libraries").EnumerateObject())
        {
            var path = Path.Combine(AppContext.BaseDirectory, "runtimes", library.Name, "native", library.Value.GetProperty("file").GetString()!);
            var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            await Assert.That(digest).IsEqualTo(library.Value.GetProperty("sha256").GetString());
        }
    }

    [Test]
    public async Task a_host_without_the_library_is_told_which_hosts_have_it()
    {
        var problem = MeshOptimizer.ProblemOf(() => throw new DllNotFoundException("no such library:\ndlopen(every path it tried)"));

        await Assert.That(problem).Contains("no such library. ");
        await Assert.That(problem).DoesNotContain("every path");
        await Assert.That(problem).Contains(MeshoptNative.Host);
        await Assert.That(problem).Contains("linux-arm64, linux-x64, osx-arm64, win-arm64, win-x64");
    }

    [Test]
    public async Task equal_vertices_share_an_index_and_a_vertex_that_differs_in_one_bit_does_not()
    {
        // 0 and 1 are equal; 2 differs in its last float, 3 in the sign of a zero; 4 is used by nothing.
        float[] vertices = [1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 1, 1, 2, 3, -0f, 9, 9, 9, 9];

        var remap = MeshOptimizer.GenerateVertexRemap([0, 1, 2, 3, 1, 0], vertices, 4, out var unique);

        await Assert.That(unique).IsEqualTo(3);
        await Assert.That(remap).IsEquivalentTo(new uint[] { 0, 0, 1, 2, uint.MaxValue }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(MeshOptimizer.RemapIndices([0, 1, 2, 3, 1, 0], remap)).IsEquivalentTo(new uint[] { 0, 0, 1, 2, 0, 0 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(MeshOptimizer.RemapVertices(vertices, 4, remap, unique)).IsEquivalentTo(new float[] { 1, 2, 3, 0, 1, 2, 3, 1, 1, 2, 3, -0f }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task the_vertex_cache_order_draws_the_same_triangles_and_transforms_fewer_vertices()
    {
        var (vertices, indices) = OptimizableMeshes.Terrain(24);
        var vertexCount = vertices.Length / Stride;

        var optimized = MeshOptimizer.OptimizeVertexCache(indices, vertexCount);

        await Assert.That(SameTriangles(vertices, indices, optimized)).IsTrue();
        var before = MeshOptimizer.AnalyzeVertexCache(indices, vertexCount);
        var after = MeshOptimizer.AnalyzeVertexCache(optimized, vertexCount);
        await Assert.That(before.Acmr).IsGreaterThan(2.5f);
        await Assert.That(after.Acmr).IsLessThan(0.8f);
        await Assert.That(after.VerticesTransformed).IsGreaterThanOrEqualTo((uint)vertexCount);
        await Assert.That(after.Atvr).IsEqualTo(after.VerticesTransformed / (float)vertexCount);
    }

    [Test]
    public async Task the_overdraw_order_draws_the_same_triangles_and_keeps_most_of_the_cache_order()
    {
        var (vertices, indices) = OptimizableMeshes.Terrain(24);
        var vertexCount = vertices.Length / Stride;
        var cached = MeshOptimizer.OptimizeVertexCache(indices, vertexCount);

        var optimized = MeshOptimizer.OptimizeOverdraw(cached, vertices, Stride, 1.05f);

        await Assert.That(SameTriangles(vertices, indices, optimized)).IsTrue();
        await Assert.That(optimized.SequenceEqual(cached)).IsFalse();
        await Assert.That(MeshOptimizer.AnalyzeVertexCache(optimized, vertexCount).Acmr).IsLessThan(1f);
    }

    [Test]
    public async Task the_fetch_order_follows_first_use_and_drops_unused_vertices()
    {
        var (vertices, indices) = OptimizableMeshes.Terrain(4);
        float[] withUnused = [.. new float[Stride], .. vertices];

        var (fetched, renumbered) = MeshOptimizer.OptimizeVertexFetch([.. indices.Select(index => index + 1)], withUnused, Stride);

        await Assert.That(fetched.Length).IsEqualTo(vertices.Length);
        await Assert.That(OptimizableMeshes.Triangles(fetched, renumbered, Stride).SequenceEqual(OptimizableMeshes.Triangles(vertices, indices, Stride))).IsTrue();
        await Assert.That(renumbered.Distinct().SequenceEqual(Enumerable.Range(0, vertices.Length / Stride).Select(i => (uint)i))).IsTrue();
    }

    [Test]
    public async Task a_flat_surface_simplifies_to_its_corners_without_error()
    {
        var (vertices, indices) = OptimizableMeshes.Terrain(16, bump: 0f);

        var simplified = MeshOptimizer.Simplify(indices, vertices, Stride, 0, 0.001f, SimplifyOptions.None, out var error);

        await Assert.That(simplified.Length).IsLessThan(indices.Length / 20);
        await Assert.That(simplified.Length).IsGreaterThanOrEqualTo(6);
        await Assert.That(simplified.Length % 3).IsEqualTo(0);
        await Assert.That(error).IsLessThan(1e-3f);
        await Assert.That(Area(vertices, simplified)).IsEqualTo(Area(vertices, indices)).Within(1e-3f);
    }

    [Test]
    public async Task simplification_stops_at_the_error_limit_or_the_target_and_says_how_far_it_went()
    {
        var (vertices, indices) = OptimizableMeshes.Terrain(24);

        var limited = MeshOptimizer.Simplify(indices, vertices, Stride, 0, 0.02f, SimplifyOptions.None, out var limitedError);
        var half = MeshOptimizer.Simplify(indices, vertices, Stride, indices.Length / 2, 1f, SimplifyOptions.None, out var halfError);

        await Assert.That(limitedError).IsGreaterThan(0f);
        await Assert.That(limitedError).IsLessThanOrEqualTo(0.02f);
        await Assert.That(limited.Length).IsLessThan(indices.Length);
        await Assert.That(half.Length).IsLessThanOrEqualTo(indices.Length / 2);
        await Assert.That(half.Length).IsGreaterThan(indices.Length / 3);
        await Assert.That(halfError).IsGreaterThan(0f);
    }

    [Test]
    public async Task the_scale_turns_a_relative_error_into_the_positions_unit()
    {
        var (vertices, indices) = OptimizableMeshes.Terrain(24);
        var scale = MeshOptimizer.SimplifyScale(vertices, Stride);
        await Assert.That(scale).IsEqualTo(24 * 0.3f);

        var relative = MeshOptimizer.Simplify(indices, vertices, Stride, 0, 0.02f, SimplifyOptions.None, out var relativeError);
        var absolute = MeshOptimizer.Simplify(indices, vertices, Stride, 0, 0.02f * scale, SimplifyOptions.ErrorAbsolute, out var absoluteError);

        await Assert.That(absolute.SequenceEqual(relative)).IsTrue();
        await Assert.That(absoluteError).IsEqualTo(relativeError * scale).Within(1e-6f);
    }

    [Test]
    public async Task a_locked_border_and_a_locked_vertex_stay()
    {
        const int cells = 12;
        var (vertices, indices) = OptimizableMeshes.Terrain(cells, bump: 0f);
        const int side = cells + 1;
        const uint middle = side * side / 2;
        var flags = new SimplifyVertex[side * side];
        flags[middle] = SimplifyVertex.Lock;

        var border = MeshOptimizer.Simplify(indices, vertices, Stride, 0, 0.01f, SimplifyOptions.LockBorder, out _);
        var free = MeshOptimizer.Simplify(indices, vertices, Stride, 0, 0.01f, SimplifyOptions.None, out _);
        var locked = MeshOptimizer.SimplifyWithAttributes(indices, vertices, Stride, [], 0, [], flags, 0, 0.01f, SimplifyOptions.None, out _);

        for (var i = 0; i < side; i++)
        {
            await Assert.That(border).Contains((uint)i);
            await Assert.That(border).Contains((uint)(i * side));
        }

        await Assert.That(free.Contains(middle)).IsFalse();
        await Assert.That(locked).Contains(middle);
    }

    [Test]
    public async Task attributes_keep_detail_that_positions_alone_do_not_show()
    {
        // A flat plate whose normals lean along one row, as a baked crease does.
        const int cells = 12;
        var (vertices, indices) = OptimizableMeshes.Terrain(cells, bump: 0f);
        for (var x = 0; x <= cells; x++)
        {
            var normal = vertices.AsSpan((cells / 2 * (cells + 1) + x) * Stride + 3, 3);
            (normal[0], normal[1], normal[2]) = (0.6f, 0.8f, 0f);
        }

        var plain = MeshOptimizer.Simplify(indices, vertices, Stride, 0, 0.01f, SimplifyOptions.None, out _);
        var weighed = MeshOptimizer.SimplifyWithAttributes(
            indices, vertices, Stride, vertices.AsSpan(3), Stride, [0.5f, 0.5f, 0.5f], [], 0, 0.01f, SimplifyOptions.None, out var error);

        await Assert.That(weighed.Length).IsGreaterThan(plain.Length * 2);
        await Assert.That(weighed.Length).IsLessThan(indices.Length);
        await Assert.That(error).IsLessThanOrEqualTo(0.01f);
    }

    [Test]
    public async Task empty_input_gives_empty_output()
    {
        await Assert.That(MeshOptimizer.GenerateVertexRemap([], [], Stride, out var unique)).IsEmpty();
        await Assert.That(unique).IsEqualTo(0);
        await Assert.That(MeshOptimizer.RemapVertices([], Stride, [], 0)).IsEmpty();
        await Assert.That(MeshOptimizer.RemapIndices([], [])).IsEmpty();
        await Assert.That(MeshOptimizer.OptimizeVertexCache([], 0)).IsEmpty();
        await Assert.That(MeshOptimizer.OptimizeOverdraw([], [], Stride, 1.05f)).IsEmpty();
        await Assert.That(MeshOptimizer.OptimizeVertexFetch([], new float[Stride], Stride).Vertices).IsEmpty();
        await Assert.That(MeshOptimizer.Simplify([], [], Stride, 0, 0.1f, SimplifyOptions.None, out var error)).IsEmpty();
        await Assert.That(error).IsEqualTo(0f);
        await Assert.That(MeshOptimizer.SimplifyScale([], Stride)).IsEqualTo(0f);
        await Assert.That(MeshOptimizer.AnalyzeVertexCache([], 0).VerticesTransformed).IsEqualTo(0u);
    }

    [Test]
    public async Task what_native_code_would_read_out_of_bounds_is_refused_before_it()
    {
        var vertices = new float[3 * Stride];
        var bad = vertices.ToArray();
        bad[Stride] = float.NaN;

        await Assert.That(() => MeshOptimizer.OptimizeVertexCache([0, 1], 3)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.OptimizeVertexCache([0, 1, 3], 3)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.OptimizeVertexFetch([0, 1, 2], new float[3 * Stride - 1], Stride)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.OptimizeVertexFetch([0, 1, 2], new float[3 * 65], 65)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.OptimizeVertexFetch([0, 1, 2], new float[6], 2)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.GenerateVertexRemap([0, 1, 9], vertices, Stride, out _)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.RemapVertices(vertices, Stride, [0, 1, 2], 2)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.RemapVertices(vertices, Stride, [0, 1], 2)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.RemapIndices([0, 1, 1], [0, uint.MaxValue])).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.OptimizeOverdraw([0, 1, 2], vertices, Stride, 0.9f)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.OptimizeOverdraw([0, 1, 2], bad, Stride, 1.05f)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.Simplify([0, 1, 2], bad, Stride, 0, 0.1f, SimplifyOptions.None, out _)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.Simplify([0, 1, 2], vertices, Stride, 4, 0.1f, SimplifyOptions.None, out _)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.Simplify([0, 1, 2], vertices, Stride, 0, float.NaN, SimplifyOptions.None, out _)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.SimplifyWithAttributes([0, 1, 2], vertices, Stride, vertices.AsSpan(3), Stride, new float[33], [], 0, 0.1f, SimplifyOptions.None, out _)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.SimplifyWithAttributes([0, 1, 2], vertices, Stride, vertices.AsSpan(Stride + 1), Stride, new float[Stride], [], 0, 0.1f, SimplifyOptions.None, out _)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.SimplifyWithAttributes([0, 1, 2], vertices, Stride, vertices.AsSpan(3), Stride, [-1f], [], 0, 0.1f, SimplifyOptions.None, out _)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.SimplifyWithAttributes([0, 1, 2], vertices, Stride, [], 0, [], new SimplifyVertex[2], 0, 0.1f, SimplifyOptions.None, out _)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.SimplifyScale(bad, Stride)).Throws<ArgumentException>();
        await Assert.That(() => MeshOptimizer.AnalyzeVertexCache([0, 1, 2], 3, cacheSize: 2)).Throws<ArgumentException>();
    }

    /// <summary>The same bits on every host: these digests were written on macOS arm64, and CI compares them on x64 Linux and Windows.</summary>
    /// <remarks>A library built with fused multiply-adds, clang's default on arm64, fails the simplification ones. They change with the pinned meshoptimizer: then record the new ones.</remarks>
    [Test]
    public async Task every_host_returns_the_same_bits()
    {
        var (vertices, indices) = OptimizableMeshes.Terrain(40);
        var cached = MeshOptimizer.OptimizeVertexCache(indices, vertices.Length / Stride);
        var overdraw = MeshOptimizer.OptimizeOverdraw(cached, vertices, Stride, 1.05f);
        var (fetched, renumbered) = MeshOptimizer.OptimizeVertexFetch(overdraw, vertices, Stride);
        var simplified = MeshOptimizer.Simplify(indices, vertices, Stride, indices.Length / 4, 1f, SimplifyOptions.None, out var error);
        var weighed = MeshOptimizer.SimplifyWithAttributes(
            indices, vertices, Stride, vertices.AsSpan(3), Stride, [0.5f, 0.5f, 0.5f, 0.1f, 0.1f], [], indices.Length / 4, 1f, SimplifyOptions.LockBorder, out var weighedError);

        await Assert.That($"cache {Digest<uint>(cached)}, overdraw {Digest<uint>(overdraw)}, fetch {Digest<float>(fetched)} {Digest<uint>(renumbered)}")
            .IsEqualTo("cache 9bed024a07e2224f, overdraw 0e07908252ebb601, fetch 2e9a512ff762dd37 ddd3a78eee9f740d");
        await Assert.That($"{simplified.Length} indices {Digest<uint>(simplified)}, error {error:R}").IsEqualTo("2400 indices 29286bb00a74162b, error 0.020022644");
        await Assert.That($"{weighed.Length} indices {Digest<uint>(weighed)}, error {weighedError:R}").IsEqualTo("2400 indices 199a9ce2b58b5013, error 0.019121608");
    }

    private static string Digest<T>(T[] values) where T : unmanaged => Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(values.AsSpan())))[..16];

    private static bool SameTriangles(float[] vertices, uint[] indices, uint[] others)
        => OptimizableMeshes.Triangles(vertices, others, Stride).Order(StringComparer.Ordinal)
            .SequenceEqual(OptimizableMeshes.Triangles(vertices, indices, Stride).Order(StringComparer.Ordinal));

    private static float Area(float[] vertices, uint[] indices)
    {
        var area = 0f;
        Vector3 At(uint index) => new(vertices.AsSpan((int)index * Stride, 3));
        for (var i = 0; i < indices.Length; i += 3) area += Vector3.Cross(At(indices[i + 1]) - At(indices[i]), At(indices[i + 2]) - At(indices[i])).Length() / 2;
        return area;
    }
}
