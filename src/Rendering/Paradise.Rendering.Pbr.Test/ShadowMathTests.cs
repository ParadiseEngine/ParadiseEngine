using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

public class ShadowMathTests
{
    [Test]
    public async Task practical_splits_span_the_camera_range_and_interpolate_uniform_and_logarithmic_spacing()
    {
        await Assert.That(CascadedShadowMath.Split(1, 100, 2, 4, 0)).IsEqualTo(50.5f);
        await Assert.That(CascadedShadowMath.Split(1, 100, 2, 4, 1)).IsEqualTo(10f);
        await Assert.That(CascadedShadowMath.Split(1, 100, 2, 4, 0.5f)).IsEqualTo(30.25f);
        for (var count = 1; count <= 4; count++)
        {
            var previous = CascadedShadowMath.Split(0.1f, 100, 0, count, 0.65f);
            await Assert.That(previous).IsEqualTo(0.1f).Within(1e-5f);
            for (var i = 1; i <= count; i++)
            {
                var next = CascadedShadowMath.Split(0.1f, 100, i, count, 0.65f);
                await Assert.That(next).IsGreaterThan(previous);
                previous = next;
            }
            await Assert.That(previous).IsEqualTo(100f).Within(1e-3f);
        }
    }

    [Test]
    public async Task cascade_fit_contains_perspective_and_orthographic_receivers_including_infinite_far_cameras()
    {
        var eye = new Vector3(3, 2, 5);
        var view = PbrMath.LookAt(eye, new Vector3(0, 1, 0), Vector3.UnitY);
        Matrix4x4.Invert(view, out var inverseView);
        foreach (var projection in new[]
        {
            PbrMath.Perspective(MathF.PI / 2, 1.5f, 0.1f, 200),
            PbrMath.Orthographic(12, 1.5f, 0.1f, 200),
            Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1.5f, 0.1f, float.PositiveInfinity),
        })
        {
            var camera = new PbrCamera { View = view, Projection = projection, Position = eye };
            var matrix = CascadedShadowMath.Fit(camera, Vector3.Normalize(new Vector3(1, 3, 2)),
                2, 25, Vector3.Zero, new Vector3(100), 1022, out var texel, out var depth);
            await Assert.That(texel).IsGreaterThan(0f);
            await Assert.That(depth.Y).IsGreaterThan(depth.X);
            foreach (var z in new[] { 2f, 25f })
                foreach (var x in new[] { -1f, 1f })
                    foreach (var y in new[] { -1f, 1f })
                    {
                        // Construct receiver corners independently from the authored FOV/size.
                        var halfHeight = projection.M34 == 0 ? 6 : z;
                        var world = Vector3.Transform(new Vector3(x * halfHeight * 1.5f, y * halfHeight, -z), inverseView);
                        var clip = Vector4.Transform(new Vector4(world, 1), matrix);
                        await Assert.That(MathF.Abs(clip.X / clip.W)).IsLessThanOrEqualTo(1f);
                        await Assert.That(MathF.Abs(clip.Y / clip.W)).IsLessThanOrEqualTo(1f);
                        await Assert.That(clip.Z / clip.W).IsGreaterThanOrEqualTo(0f);
                        await Assert.That(clip.Z / clip.W).IsLessThanOrEqualTo(1f);
                    }
        }
    }

    [Test]
    public async Task cascade_projection_is_stable_during_sub_texel_lateral_camera_motion()
    {
        var camera = new PbrCamera { View = Matrix4x4.Identity, Projection = PbrMath.Perspective(MathF.PI / 2, 1, 0.1f, 100) };
        var a = CascadedShadowMath.Fit(camera, Vector3.UnitY, 1, 10, Vector3.Zero, new Vector3(100), 1022, out var texel, out _);
        var shift = new Vector3(texel * 0.2f, 0, 0);
        var moved = camera with { View = Matrix4x4.CreateTranslation(-shift), Position = shift };
        var b = CascadedShadowMath.Fit(moved, Vector3.UnitY, 1, 10, Vector3.Zero, new Vector3(100), 1022, out var nextTexel, out _);
        await Assert.That(nextTexel).IsEqualTo(texel);
        foreach (var point in new[] { Vector3.Zero, new Vector3(3, 2, -5) })
        {
            var p = Vector3.Transform(point, a);
            var q = Vector3.Transform(point, b);
            await Assert.That(q.X).IsEqualTo(p.X).Within(1e-6f);
            await Assert.That(q.Y).IsEqualTo(p.Y).Within(1e-6f);
        }
    }

    [Test]
    public async Task atlas_reduces_whole_point_lights_then_rejects_them_without_partial_faces()
    {
        var allocator = new ShadowAtlasAllocator();
        var allocations = Admit(allocator, 512,
        [
            new ShadowAtlasRequest(0, 1, 256, 20),
            new ShadowAtlasRequest(1, 6, 512, 10),
            new ShadowAtlasRequest(2, 6, 512, 0),
            new ShadowAtlasRequest(3, 1, 128, -1),
        ]);
        await Assert.That(allocations[0][0].Size).IsEqualTo(256u);
        await Assert.That(allocations[1].Length).IsEqualTo(6);
        await Assert.That(allocations[1].All(t => t.Size == 128)).IsTrue();
        await Assert.That(allocations.ContainsKey(2)).IsTrue();
        await Assert.That(allocations.ContainsKey(3)).IsFalse();
        await CheckTiles(512, allocations.Values.SelectMany(t => t)).ConfigureAwait(false);
        var rejected = Admit(allocator, 256, [new ShadowAtlasRequest(0, 6, 256, 1), new ShadowAtlasRequest(1, 1, 256, 0)]);
        await Assert.That(rejected.ContainsKey(0)).IsFalse();
        await Assert.That(rejected[1][0].Size).IsEqualTo(256u);
    }

    [Test]
    public async Task atlas_preserves_steady_allocations_and_reuses_freed_tiles_without_overlap()
    {
        var allocator = new ShadowAtlasAllocator();
        ShadowAtlasRequest[] requests = [new(0, 4, 256, 1), new(1, 6, 256, 0), new(2, 1, 512, 0)];
        var first = Admit(allocator, 1024, requests);
        var same = Admit(allocator, 1024, [.. requests.Reverse()]);
        foreach (var key in first.Keys)
            await Assert.That(first[key].SequenceEqual(same[key])).IsTrue();
        var changed = Admit(allocator, 1024, [requests[0], requests[2], new(3, 6, 256, 0)]);
        await Assert.That(changed.ContainsKey(1)).IsFalse();
        await Assert.That(changed.ContainsKey(3)).IsTrue();
        await CheckTiles(1024, changed.Values.SelectMany(t => t)).ConfigureAwait(false);
        var shrunk = Admit(allocator, 512, requests);
        await CheckTiles(512, shrunk.Values.SelectMany(t => t)).ConfigureAwait(false);
        var important = Admit(allocator, 512, [new(0, 1, 512, -1), new(9, 1, 512, 10)]);
        await Assert.That(important.Keys.Single()).IsEqualTo(9);
    }

    /// <summary>More faces than a frame has views: the lights that keep theirs are the most important, wherever they
    /// stand in the scene, each whole, and a less important light that needs fewer views takes what is left.</summary>
    [Test]
    public async Task the_view_limit_drops_the_least_important_lights_whole()
    {
        var allocator = new ShadowAtlasAllocator();
        var requests = Enumerable.Range(0, 300).Select(light => new ShadowAtlasRequest(light, 6, 128, light)).ToArray();
        const int limit = ShadowFeature.DefaultViewBudget;
        allocator.Allocate(8192, requests, maxViews: limit);
        for (var light = 0; light < 300; light++)
            await Assert.That(allocator.Tiles(light).Length).IsEqualTo(light >= 300 - limit / 6 ? 6 : 0);
        await Assert.That(allocator.PastViewLimit).IsEqualTo(300 - limit / 6);
        var kept = allocator.Tiles(299).ToArray();

        requests[0] = new ShadowAtlasRequest(0, 1, 128, -1);
        allocator.Allocate(8192, requests, maxViews: limit + 1);
        await Assert.That(allocator.Tiles(0).Length).IsEqualTo(1);
        await Assert.That(allocator.Tiles(1).Length).IsEqualTo(0);
        await Assert.That(allocator.PastViewLimit).IsEqualTo(299 - limit / 6);
        await Assert.That(allocator.Tiles(299).SequenceEqual(kept)).IsTrue();
        await Assert.That(allocator.Tiles(5000).IsEmpty).IsTrue();
    }

    /// <summary>The largest atlas holds <see cref="FrameUniformsGpu.MaxShadowViews"/> of the smallest tiles and no more:
    /// what the most a view budget can be is taken from. Past it the atlas has no room, whatever the limit.</summary>
    [Test]
    public async Task the_largest_atlas_holds_the_most_views_a_budget_can_ask_for()
    {
        var lights = FrameUniformsGpu.MaxShadowViews / 6 + 1;
        var requests = Enumerable.Range(0, lights).Select(light => new ShadowAtlasRequest(light, 6, 128, 0)).ToArray();
        foreach (var share in new[] { false, true })
        {
            var allocator = new ShadowAtlasAllocator();
            allocator.Allocate(8192, Shared(requests, share), maxViews: int.MaxValue);
            var tiles = Enumerable.Range(0, lights).SelectMany(light => allocator.Tiles(light).ToArray()).ToArray();
            await Assert.That(tiles.Length).IsEqualTo(FrameUniformsGpu.MaxShadowViews / 6 * 6);
            await Assert.That(allocator.Tiles(lights - 1).IsEmpty).IsTrue();
            await Assert.That(allocator.PastViewLimit).IsEqualTo(0);
            await Assert.That(tiles.All(tile => tile.Size == 128 && tile.X % 128 == 0 && tile.Y % 128 == 0 && tile.X < 8192 && tile.Y < 8192)).IsTrue();
            await Assert.That(tiles.Select(tile => (tile.X, tile.Y)).Distinct().Count()).IsEqualTo(tiles.Length);
        }
    }

    private static ShadowAtlasRequest[] Shared(IEnumerable<ShadowAtlasRequest> requests, bool share) =>
        [.. requests.Select(request => request with { Shares = share && request.Views != 4 })];

    /// <summary>A sun and forty point lights that ask for more than the atlas holds: in turn, the first take it all and the
    /// rest get nothing; sharing, every one is admitted, under one ceiling, and the sun is as sharp.</summary>
    [Test]
    public async Task sharing_lights_are_lowered_together_before_any_is_dropped()
    {
        var requests = new List<ShadowAtlasRequest> { new(0, 4, 1024, 0) };
        for (var light = 1; light <= 40; light++) requests.Add(new(light, 6, light <= 10 ? 512u : 256u, 0));

        var inTurn = Admit(new ShadowAtlasAllocator(), 4096, Shared(requests, share: false));
        var shared = Admit(new ShadowAtlasAllocator(), 4096, Shared(requests, share: true));

        await Assert.That(inTurn.Count).IsLessThan(15);
        await Assert.That(inTurn[1][0].Size).IsEqualTo(512u);
        await Assert.That(shared.Count).IsEqualTo(41);
        await Assert.That(shared[0].All(tile => tile.Size == 1024)).IsTrue();
        // 240 tiles of 256 are more than the 12 M texels the sun leaves; of 128, a third of them.
        await Assert.That(shared.Where(light => light.Key > 0).All(light => light.Value.All(tile => tile.Size == 128))).IsTrue();
        await CheckTiles(4096, shared.Values.SelectMany(tiles => tiles)).ConfigureAwait(false);
    }

    [Test]
    public async Task sharing_changes_nothing_while_every_light_fits()
    {
        ShadowAtlasRequest[] requests = [new(0, 4, 1024, 0), new(1, 6, 512, 0), new(2, 6, 256, 0), new(3, 1, 1024, 0), new(4, 1, 128, 3)];
        var inTurn = Admit(new ShadowAtlasAllocator(), 4096, Shared(requests, share: false));
        var shared = Admit(new ShadowAtlasAllocator(), 4096, Shared(requests, share: true));
        await Assert.That(shared.Count).IsEqualTo(requests.Length);
        foreach (var (light, tiles) in inTurn)
            await Assert.That(shared[light].Select(tile => tile.Size)).IsEquivalentTo(tiles.Select(tile => tile.Size));
    }

    /// <summary>Three spots that ask for larger tiles than the sun's, and fill the atlas with it exactly: placed after the
    /// sun they would find its cascades across two of the places they need.</summary>
    [Test]
    public async Task a_sun_does_not_break_up_the_room_larger_sharing_lights_fit_in()
    {
        ShadowAtlasRequest[] requests = [new(0, 4, 1024, 0), new(1, 1, 2048, 0), new(2, 1, 2048, 0), new(3, 1, 2048, 0)];
        var admitted = Admit(new ShadowAtlasAllocator(), 4096, Shared(requests, share: true));
        await Assert.That(admitted[0].All(tile => tile.Size == 1024)).IsTrue();
        for (var light = 1; light <= 3; light++) await Assert.That(admitted[light][0].Size).IsEqualTo(2048u);
        await CheckTiles(4096, admitted.Values.SelectMany(tiles => tiles)).ConfigureAwait(false);
    }

    /// <summary>Over many random scenes: where every light fits an empty atlas at what it asks for, sharing gives each the
    /// same, and a sun is never lowered while it and the smallest tiles of the rest fit. Tiles kept from another scene can
    /// split the room for a larger light of a lower priority, sharing or not, so there only the tiles are checked.</summary>
    [Test]
    public async Task sharing_never_lowers_lights_that_all_fit_nor_a_sun_for_the_others()
    {
        var random = new Random(583);
        var kept = new ShadowAtlasAllocator();
        var fitted = 0;
        for (var scene = 0; scene < 400; scene++)
        {
            var requests = Enumerable.Range(0, random.Next(1, 24)).Select(light => random.Next(6) == 0
                ? new ShadowAtlasRequest(light, 4, 256u << random.Next(3), random.Next(2))
                : new ShadowAtlasRequest(light, random.Next(3) == 0 ? 6 : 1, 128u << random.Next(5), random.Next(2))).ToArray();
            var texels = requests.Sum(request => (long)request.Views * request.Resolution * request.Resolution);
            var inTurn = Admit(new ShadowAtlasAllocator(), 4096, requests);
            var fits = inTurn.Count == requests.Length && requests.All(request => inTurn[request.Light][0].Size == request.Resolution);
            foreach (var allocator in new[] { new ShadowAtlasAllocator(), kept })
            {
                var shared = Admit(allocator, 4096, Shared(requests, share: true));
                await CheckTiles(4096, shared.Values.SelectMany(tiles => tiles)).ConfigureAwait(false);
                foreach (var request in requests)
                {
                    var size = shared.TryGetValue(request.Light, out var tiles) ? tiles[0].Size : 0;
                    if (allocator == kept) continue;
                    if (fits && size != request.Resolution)
                        throw new InvalidOperationException($"Scene {scene}: {texels} texels fit, but light {request.Light} got {size} of {request.Resolution}.");
                    var sunsAndSmallest = requests.Where(other => other.Priority >= request.Priority)
                        .Sum(other => (long)other.Views * (other.Views == 4 ? other.Resolution * other.Resolution : 128 * 128));
                    if (request.Views == 4 && request.Priority == 1 && sunsAndSmallest <= 4096 * 4096 && size != request.Resolution)
                        throw new InvalidOperationException($"Scene {scene}: sun {request.Light} got {size} of {request.Resolution}.");
                }
            }
            if (fits) fitted++;
        }
        // Not vacuous: scenes that fit and scenes that do not.
        await Assert.That(fitted).IsGreaterThan(40).And.IsLessThan(360);
    }

    /// <summary>A light asks for less than the ceiling keeps what it asks for; one of a higher priority is no part of the
    /// group; a lower priority divides what is left.</summary>
    [Test]
    public async Task sharing_stays_within_a_priority_and_under_each_lights_own_resolution()
    {
        var requests = new List<ShadowAtlasRequest> { new(0, 6, 512, 5) };
        for (var light = 1; light <= 8; light++) requests.Add(new(light, 1, light == 8 ? 128u : 1024u, 0));
        for (var light = 9; light <= 12; light++) requests.Add(new(light, 1, 1024, -1));
        var admitted = Admit(new ShadowAtlasAllocator(), 2048, Shared(requests, share: true));
        await Assert.That(admitted[0].All(tile => tile.Size == 512)).IsTrue();
        for (var light = 1; light <= 7; light++) await Assert.That(admitted[light][0].Size).IsEqualTo(512u);
        await Assert.That(admitted[8][0].Size).IsEqualTo(128u);
        for (var light = 9; light <= 12; light++) await Assert.That(admitted[light][0].Size).IsEqualTo(256u);
        await CheckTiles(2048, admitted.Values.SelectMany(tiles => tiles)).ConfigureAwait(false);
    }

    [Test]
    public async Task sharing_drops_the_last_lights_when_not_even_the_smallest_tiles_fit()
    {
        var requests = Enumerable.Range(0, 20).Select(light => new ShadowAtlasRequest(light, 1, 512, 0, Shares: true)).ToArray();
        var admitted = Admit(new ShadowAtlasAllocator(), 512, requests);
        await Assert.That(admitted.Keys.Order()).IsEquivalentTo(Enumerable.Range(0, 16));

        // The view limit drops the last too, and those it leaves out take no room from the rest.
        var allocator = new ShadowAtlasAllocator();
        allocator.Allocate(512, requests, maxViews: 4);
        for (var light = 0; light < 20; light++)
            await Assert.That(allocator.Tiles(light).Length).IsEqualTo(light < 4 ? 1 : 0);
        await Assert.That(allocator.Tiles(0)[0].Size).IsEqualTo(256u);
    }

    /// <summary>The same lights keep the same tiles from frame to frame, so sharing does not redraw a still scene.</summary>
    [Test]
    public async Task sharing_lights_keep_their_tiles_and_plan_without_allocating()
    {
        var allocator = new ShadowAtlasAllocator();
        var requests = Enumerable.Range(0, 60).Select(light => new ShadowAtlasRequest(light, light % 3 == 0 ? 6 : 1, 128u << light % 4, light % 2, Shares: true)).ToArray();
        var first = Admit(allocator, 2048, requests);
        var second = Admit(allocator, 2048, requests);
        var third = Admit(allocator, 2048, [.. requests.Reverse()]);
        await Assert.That(second.Count).IsEqualTo(first.Count);
        foreach (var light in first.Keys)
        {
            await Assert.That(second[light].SequenceEqual(first[light])).IsTrue();
            await Assert.That(third[light].SequenceEqual(first[light])).IsTrue();
        }
        await CheckTiles(2048, second.Values.SelectMany(tiles => tiles)).ConfigureAwait(false);
        var before = GC.GetAllocatedBytesForCurrentThread();
        allocator.Allocate(2048, requests);
        await Assert.That(GC.GetAllocatedBytesForCurrentThread() - before).IsEqualTo(0L);
    }

    [Test]
    public async Task atlas_planning_allocates_nothing_once_warm()
    {
        var allocator = new ShadowAtlasAllocator();
        ShadowAtlasRequest[] requests = [new(0, 4, 4096, 1), new(3, 6, 512, 0), new(7, 1, 1024, 2)];
        allocator.Allocate(4096, requests);
        allocator.Allocate(4096, requests);
        var before = GC.GetAllocatedBytesForCurrentThread();
        allocator.Allocate(4096, requests);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(allocator.Tiles(3).Length).IsEqualTo(6);
    }

    [Test]
    public async Task atlas_refuses_a_duplicate_light_an_impossible_view_count_or_size_keeping_its_last_result()
    {
        var allocator = new ShadowAtlasAllocator();
        allocator.Allocate(512, [new(2, 1, 256, 0)]);
        var kept = allocator.Tiles(2).ToArray();
        await Assert.That(() => allocator.Allocate(512, [new(1, 1, 128, 0), new(1, 6, 128, 0)])).Throws<ArgumentException>();
        await Assert.That(() => allocator.Allocate(512, [new(0, 7, 128, 0)])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => allocator.Allocate(512, [new(FrameUniformsGpu.MaxSceneLights, 1, 128, 0)])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => allocator.Allocate(uint.MaxValue, [new(2, 1, 256, 0)])).Throws<OverflowException>();
        await Assert.That(allocator.Tiles(2).SequenceEqual(kept)).IsTrue();
        allocator.Allocate(512, [new(0, 1, 256, -1), new(2, 1, 256, 0)]);
        await Assert.That(allocator.Tiles(2).SequenceEqual(kept)).IsTrue();
    }

    /// <summary>Every admitted light's tiles, copied: the allocator reuses its storage on the next call.</summary>
    private static Dictionary<int, ShadowAtlasTile[]> Admit(ShadowAtlasAllocator allocator, uint size, ShadowAtlasRequest[] requests)
    {
        allocator.Allocate(size, requests);
        var admitted = new Dictionary<int, ShadowAtlasTile[]>();
        foreach (var request in requests)
        {
            var tiles = allocator.Tiles(request.Light);
            if (!tiles.IsEmpty) admitted.Add(request.Light, tiles.ToArray());
        }
        return admitted;
    }

    private static async Task CheckTiles(uint size, IEnumerable<ShadowAtlasTile> source)
    {
        var tiles = source.ToArray();
        for (var i = 0; i < tiles.Length; i++)
        {
            var a = tiles[i];
            await Assert.That(a.X + a.Size).IsLessThanOrEqualTo(size);
            await Assert.That(a.Y + a.Size).IsLessThanOrEqualTo(size);
            for (var j = 0; j < i; j++)
            {
                var b = tiles[j];
                await Assert.That(a.X >= b.X + b.Size || b.X >= a.X + a.Size ||
                                 a.Y >= b.Y + b.Size || b.Y >= a.Y + a.Size).IsTrue();
            }
        }
    }
}
