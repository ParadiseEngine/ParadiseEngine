using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Local lights keep their shadow views between frames (#523). Every case renders the same steps with
/// caching and with <see cref="ShadowFeature.ForceRedraw"/> on one device, and after each frame the depth in every
/// view's tile, its guard included, and the frame's image must be identical.</summary>
[NotInParallel]
public class ShadowCacheTests
{
    private const uint Size = 128;
    private const uint AtlasSize = 1024;
    // One spot light and the six faces of a point light.
    private const int LocalViews = 7;
    private const int Cascades = 2;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    [Test]
    public async Task a_still_room_keeps_every_local_view_and_draws_nothing_into_it()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);

        var first = pair.Frame();
        await Assert.That(first.Unkept).IsEqualTo(LocalViews);
        await Assert.That(first.Cascades).IsEqualTo(Cascades);
        var drawnFirst = pair.CachedShadows.DrawCalls;
        for (var frame = 0; frame < 3; frame++)
        {
            var still = pair.Frame();
            await Assert.That(still.KeptViews).IsEqualTo(LocalViews);
            await Assert.That(still.RedrawnViews).IsEqualTo(Cascades);
            await Assert.That(pair.CachedShadows.DrawCalls).IsLessThan(drawnFirst);
        }
        await Assert.That(pair.CachedShadows.DrawCalls).IsLessThan(pair.ForcedShadows.DrawCalls);

        // What the feature cannot see is the caller's to say.
        pair.CachedShadows.InvalidateKeptViews();
        await Assert.That(pair.Frame().Unkept).IsEqualTo(LocalViews);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task a_door_that_moves_stops_and_moves_again_redraws_only_while_it_moves()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        pair.Change(room => room.Door.Model *= Matrix4x4.CreateTranslation(0.3f, 0, 0));
        var moved = pair.Frame();
        await Assert.That(moved.Casters).IsGreaterThan(0);
        await Assert.That(moved.Casters + moved.KeptViews).IsEqualTo(LocalViews);

        var stopped = pair.Frame();
        await Assert.That(stopped.KeptViews).IsEqualTo(LocalViews);

        pair.Change(room => room.Door.Model *= Matrix4x4.CreateTranslation(-0.6f, 0, 0.2f));
        var again = pair.Frame();
        await Assert.That(again.Casters).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task a_caster_that_leaves_a_light_s_reach_redraws_where_it_was_and_then_nothing()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        pair.Change(room => room.Pillar.Model = Matrix4x4.CreateTranslation(60, 0.75f, 0));
        var left = pair.Frame();
        await Assert.That(left.Casters).IsGreaterThan(0);

        // Moving where no view reaches changes nothing any view holds.
        pair.Change(room => room.Pillar.Model = Matrix4x4.CreateTranslation(70, 0.75f, 0));
        var away = pair.Frame();
        await Assert.That(away.KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task a_caster_removed_or_added_redraws_the_views_it_reaches()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        pair.Change(room => room.Scene.Instances.Remove(room.Door));
        var removed = pair.Frame();
        await Assert.That(removed.Casters).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);

        pair.Change(room => room.Scene.Instances.Add(room.Door));
        var added = pair.Frame();
        await Assert.That(added.Casters).IsGreaterThan(0);

        pair.Change(room => room.Scene.Instances.Add(new PbrInstance
        {
            Mesh = room.Box,
            Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(-0.8f, 0.2f, -0.6f),
        }));
        await Assert.That(pair.Frame().Casters).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task a_cutout_caster_whose_alpha_or_texture_changes_redraws_its_views()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        foreach (var material in new Func<Room, int>[] { room => room.FlippedCard, room => room.FadedCard, room => room.MaskedCard })
        {
            pair.Change(room => room.Card.Mesh.Primitives[0] = room.Card.Mesh.Primitives[0] with { MaterialId = material(room) });
            var changed = pair.Frame();
            await Assert.That(changed.Casters).IsGreaterThan(0);
            await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
        }
    }

    [Test]
    public async Task a_light_that_moves_turns_or_changes_range_redraws_its_own_views_only()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        foreach (var change in new Action<PbrLight>[]
        {
            spot => spot.Position += new Vector3(0.4f, 0, 0),
            spot => spot.Direction = Vector3.Normalize(new Vector3(0.3f, 1, 0)),
            spot => spot.Range = 7,
            spot => spot.SpotOuterDegrees = 60,
        })
        {
            pair.Change(room => change(room.Spot));
            var turned = pair.Frame();
            await Assert.That(turned.Light).IsEqualTo(1);
            await Assert.That(turned.KeptViews).IsEqualTo(LocalViews - 1);
        }

        pair.Change(room => room.Point.Position += new Vector3(0, 0.3f, 0));
        var point = pair.Frame();
        await Assert.That(point.Light).IsEqualTo(6);
        await Assert.That(point.KeptViews).IsEqualTo(1);
    }

    [Test]
    public async Task lights_added_and_removed_repack_the_atlas_and_redraw_what_moved()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        // A higher priority light at a larger resolution is admitted first and takes the first free place.
        pair.Change(room => room.Scene.Lights.Insert(0, new PbrLight
        {
            Type = PbrLightType.Spot, Position = new Vector3(-2, 3.5f, 1), Direction = Vector3.UnitY, Range = 8,
            SpotOuterDegrees = 60, Intensity = 6, CastsShadows = true, ShadowResolution = 512, ShadowPriority = 10,
        }));
        var added = pair.Frame();
        await Assert.That(added.Unkept + added.Tile + added.Light).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews + 1);

        pair.Change(room => room.Scene.Lights.RemoveAt(0));
        pair.Frame();
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task an_atlas_or_map_resize_redraws_every_view_in_its_new_tile()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        pair.Configure(shadows => shadows.AtlasSize = 2048);
        var resized = pair.Frame();
        await Assert.That(resized.Unkept).IsEqualTo(LocalViews);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);

        // The spot light picks its resolution from the map size, so its tile grows.
        pair.Configure(shadows => shadows.MapSize = 512);
        var remapped = pair.Frame();
        await Assert.That(remapped.Tile).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task a_skinned_caster_redraws_every_local_view_while_it_is_in_the_frame()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        pair.Change(room => room.Scene.Instances.Add(room.Skinned));
        for (var frame = 0; frame < 3; frame++)
        {
            var pose = Matrix4x4.CreateTranslation(0.1f * frame, 0, 0);
            pair.Change(room => room.Renderer.SetJointPalette(0, [pose]));
            var posed = pair.Frame();
            await Assert.That(posed.Deforming + posed.Unkept).IsEqualTo(LocalViews);
        }

        pair.Change(room => room.Scene.Instances.Remove(room.Skinned));
        await Assert.That(pair.Frame().Deforming).IsEqualTo(LocalViews);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task a_dropped_frame_draws_nothing_that_counts_and_the_next_frame_draws_it_again()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        // The door moves in a frame that never runs; the next frame must still draw it where it now is.
        pair.Change(room => room.Door.Model *= Matrix4x4.CreateTranslation(0.4f, 0, 0));
        var dropped = pair.Frame(drop: true);
        await Assert.That(dropped.Casters).IsGreaterThan(0);
        var redrawn = pair.Frame();
        await Assert.That(redrawn.Unkept).IsEqualTo(dropped.Casters);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);

        // Moved and moved back across a dropped frame: the views the dropped frame would have drawn are drawn again.
        pair.Change(room => room.Door.Model *= Matrix4x4.CreateTranslation(-0.4f, 0, 0));
        pair.Frame(drop: true);
        pair.Change(room => room.Door.Model *= Matrix4x4.CreateTranslation(0.4f, 0, 0));
        pair.Frame();

        // A still frame dropped keeps what it kept.
        await Assert.That(pair.Frame(drop: true).KeptViews).IsEqualTo(LocalViews);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    [Arguments(PbrFogIntegration.Froxels)]
    [Arguments(PbrFogIntegration.RayMarch)]
    public async Task fog_and_probe_gi_read_the_kept_tiles_as_they_read_redrawn_ones(PbrFogIntegration integration)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, renderer =>
        {
            var room = Room.Build(renderer);
            room.Scene.Fog = new PbrFog
            {
                Enabled = true, Density = 0.15f, LightScattering = true, Albedo = Vector3.One, Integration = integration,
            };
            renderer.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi
            {
                Enabled = true, RaysPerProbe = 16, ProbesPerFrame = 8,
                Volume = new PbrProbeVolume(new Vector3(-3, 0, -3), new Vector3(3), 3, 2, 3),
            };
            return room;
        });
        pair.Change(room => room.Renderer.BuildTraceGeometry());
        pair.Frame();
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
        pair.Change(room => room.Door.Model *= Matrix4x4.CreateTranslation(0.3f, 0, 0));
        await Assert.That(pair.Frame().Casters).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task culling_small_casters_redraws_kept_views_once_when_it_changes_and_keeps_them_after()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        // Pebbles under both lights, some a few texels across, which the views keep or drop as the setting says.
        pair.Change(room =>
        {
            for (var i = 0; i < 24; i++)
                room.Scene.Instances.Add(new PbrInstance
                {
                    Mesh = room.Box,
                    Model = Matrix4x4.CreateScale(0.02f + i * 0.006f) * Matrix4x4.CreateTranslation(i % 6 * 0.7f - 1.2f, 0.4f, i / 6 * 0.6f - 0.6f),
                });
        });
        pair.Frame();
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);

        foreach (var texels in new[] { 3f, 6f, 0f, 4f })
        {
            pair.Change(room => room.Scene.Visibility.MinShadowTexels = texels);
            await Assert.That(pair.Frame().Unkept).IsEqualTo(LocalViews);
            await Assert.That(pair.CachedShadows.SmallDrawCount > 0).IsEqualTo(texels > 0f);
            await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
        }

        // The band decides too, and an exemption is a change of the caster it is given to.
        pair.Change(room => room.Scene.Lod.Hysteresis = 0.5f);
        await Assert.That(pair.Frame().Unkept).IsEqualTo(LocalViews);
        pair.Change(room => room.Scene.Instances[^24].CullWhenSmall = false);
        var exempt = pair.Frame();
        await Assert.That(exempt.Casters).IsGreaterThan(0);
        await Assert.That(exempt.KeptViews).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);

        // One that leaves the list moves every later caster's place, and the kept views their memory with it.
        pair.Change(room => room.Scene.Instances.RemoveAt(room.Scene.Instances.Count - 20));
        pair.Frame();
        pair.Change(room => room.Scene.Instances[^3].Model = Matrix4x4.CreateScale(1.2f) * room.Scene.Instances[^3].Model);
        pair.Frame();
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);

        // The camera's setting is not the shadows'.
        pair.Change(room => room.Scene.Visibility.MinScreenPixels = 3f);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task gpu_driven_casters_redraw_the_views_they_reach_every_frame()
    {
        using var backend = Backend();
        if (backend is null) return;
        if (!backend.SupportsIndirectFirstInstance)
        {
            GpuRequirement.Skip("The adapter offers no indirect first instance, so nothing is GPU-driven.");
            return;
        }
        using var pair = new Pair(backend, renderer =>
        {
            var room = Room.Build(renderer);
            room.Scene.Visibility.GpuDriven = true;
            return room;
        });
        pair.Frame();
        for (var frame = 0; frame < 2; frame++)
        {
            var steady = pair.Frame();
            await Assert.That(steady.GpuDriven).IsGreaterThan(0);
            await Assert.That(steady.GpuDriven + steady.KeptViews).IsEqualTo(LocalViews);
        }
        pair.Change(room => room.Pillar.Model = Matrix4x4.CreateTranslation(1.5f, 0.75f, 0.5f));
        pair.Frame();
    }

    [Test]
    public async Task a_churn_that_reaches_every_view_redraws_them_and_still_frames_keep_them_again()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        // Forty small boxes over the floor, in reach of both lights, and one on each side of the point light and above
        // it, so that some box reaches every face.
        pair.Change(room =>
        {
            for (var i = 0; i < 40; i++)
                room.Scene.Instances.Add(new PbrInstance
                {
                    Mesh = room.Box,
                    Model = Matrix4x4.CreateScale(0.2f) * Matrix4x4.CreateTranslation(i % 8 * 0.6f - 2, 0.1f + i / 8 * 0.3f, i / 8 * 0.5f - 1),
                });
            foreach (var side in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ, Vector3.UnitY })
                room.Scene.Instances.Add(new PbrInstance
                {
                    Mesh = room.Box, Model = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(room.Point.Position + side * 2.5f),
                });
        });
        pair.Frame();
        pair.Frame();

        // Every caster but the floor moves, every frame. The first frame compares them, up to the first boxes that
        // reach each view; then a churn takes a sample of them alone and draws every view (#533).
        for (var frame = 0; frame < 6; frame++)
        {
            var step = Matrix4x4.CreateTranslation(0.05f, 0, frame % 2 == 0 ? 0.03f : -0.03f);
            pair.Change(room =>
            {
                foreach (var instance in room.Scene.Instances.Skip(1)) instance.Model *= step;
            });
            var churn = pair.Frame();
            await Assert.That(churn.Casters + churn.Churn).IsEqualTo(LocalViews);
            if (frame == 0) await Assert.That(churn.Casters).IsEqualTo(LocalViews);
            if (frame == 1) await Assert.That(churn.Churn).IsEqualTo(LocalViews);
        }
        // The first still frame takes every caster again, and the next keeps every view.
        await Assert.That(pair.Frame().Churn).IsEqualTo(LocalViews);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);

        // One box moving again redraws only what it reaches.
        pair.Change(room => room.Scene.Instances[^1].Model *= Matrix4x4.CreateTranslation(0.1f, 0, 0));
        var one = pair.Frame();
        await Assert.That(one.Casters).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task a_frame_that_compares_nothing_still_becomes_the_baseline()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        var inReach = Matrix4x4.CreateScale(0.5f, 1.5f, 0.5f) * Matrix4x4.CreateTranslation(2.5f, 0.75f, 1.5f);
        pair.Change(room => room.Pillar.Model = Matrix4x4.CreateTranslation(60, 0.75f, 0));
        pair.Frame();
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);

        // No view is a candidate, so nothing is compared, while the pillar comes into reach.
        pair.CachedShadows.InvalidateKeptViews();
        pair.Change(room => room.Pillar.Model = inReach);
        await Assert.That(pair.Frame().Unkept).IsEqualTo(LocalViews);

        // Leaving again must redraw where it was in that frame: compared with the frame before it, the pillar
        // would go from nowhere to nowhere, and its shadow would stay in the tiles.
        pair.Change(room => room.Pillar.Model = Matrix4x4.CreateTranslation(70, 0.75f, 0));
        var left = pair.Frame();
        await Assert.That(left.Casters).IsGreaterThan(0);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    /// <summary>A light that flickers through zero costs its views no redraw, and neither does any other light, whether it
    /// is listed before or after it.</summary>
    [Test]
    public async Task a_light_that_flickers_through_zero_keeps_every_view()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
        foreach (var dark in new Action<Room, bool>[]
        {
            (room, off) => room.Spot.Intensity = off ? 0 : 14,
            (room, off) => room.Point.Color = off ? Vector3.Zero : Vector3.One,
            (room, off) => room.Spot.Intensity = room.Point.Intensity = off ? 0 : 12,
            (room, off) => room.Scene.Lights[0].Intensity = off ? 0 : 0.6f,
        })
            for (var cycle = 0; cycle < 3; cycle++)
            {
                pair.Change(room => dark(room, true));
                for (var frame = 0; frame <= cycle; frame++)
                {
                    var off = pair.Frame();
                    await Assert.That(off.HeldViews + off.KeptViews).IsEqualTo(LocalViews);
                    await Assert.That(off.RedrawnViews - off.Cascades).IsEqualTo(0);
                }
                pair.Change(room => dark(room, false));
                var on = pair.Frame();
                await Assert.That(on.KeptViews).IsEqualTo(LocalViews);
                await Assert.That(on.HeldViews).IsEqualTo(0);
            }
    }

    [Test]
    public async Task a_caster_that_moves_while_a_light_is_dark_redraws_the_views_it_reached_when_the_light_returns()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Frame();

        pair.Change(room => room.Spot.Intensity = room.Point.Intensity = 0);
        await Assert.That(pair.Frame().HeldViews).IsEqualTo(LocalViews);
        pair.Change(room => room.Pillar.Model *= Matrix4x4.CreateTranslation(0.2f, 0, 0));
        var held = pair.Frame().HeldViews;
        await Assert.That(held).IsBetween(1, LocalViews - 1);
        pair.Change(room => room.Spot.Intensity = room.Point.Intensity = 12);
        var back = pair.Frame();
        await Assert.That(back.KeptViews).IsEqualTo(held);
        await Assert.That(back.Unkept).IsEqualTo(LocalViews - held);
        await Assert.That(pair.Frame().KeptViews).IsEqualTo(LocalViews);
    }

    [Test]
    public async Task a_light_dark_for_long_gives_its_place_up()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pair = new Pair(backend, Room.Build);
        pair.Frame();
        pair.Change(room => room.Point.Intensity = 0);
        for (var frame = 0; frame < ShadowFeature.HeldFrames; frame++) pair.Cached.Renderer.RenderFrame(pair.Cached.Scene);
        await Assert.That(pair.CachedShadows.CacheStatistics.HeldViews).IsEqualTo(6);
        pair.Cached.Renderer.RenderFrame(pair.Cached.Scene);
        await Assert.That(pair.CachedShadows.CacheStatistics.HeldViews).IsEqualTo(0);
        await Assert.That(pair.CachedShadows.CacheStatistics.KeptViews).IsEqualTo(1);
        pair.Change(room => room.Point.Intensity = 10);
        pair.Cached.Renderer.RenderFrame(pair.Cached.Scene);
        await Assert.That(pair.CachedShadows.CacheStatistics.Unkept).IsEqualTo(6);
        await Assert.That(pair.CachedShadows.CacheStatistics.KeptViews).IsEqualTo(1);
    }

    /// <summary>The same steps through two renderers on one device, one caching and one forced to redraw.</summary>
    private sealed class Pair : IDisposable
    {
        private readonly IReadbackRenderer _backend;
        private readonly RecordingRenderer _cachedDevice;
        private readonly AtlasCapture _cachedAtlas;
        private readonly AtlasCapture _forcedAtlas;

        public Pair(IReadbackRenderer backend, Func<PbrRenderer, Room> build)
        {
            _backend = backend;
            _cachedDevice = new RecordingRenderer(backend);
            Cached = build(new PbrRenderer(_cachedDevice, new FeatureSwitches(), Size, Size));
            Forced = build(new PbrRenderer(backend, new FeatureSwitches(), Size, Size));
            CachedShadows = Cached.Renderer.Pipeline.Find<ShadowFeature>()!;
            ForcedShadows = Forced.Renderer.Pipeline.Find<ShadowFeature>()!;
            ForcedShadows.ForceRedraw = true;
            Configure(shadows =>
            {
                shadows.AtlasSize = AtlasSize;
                shadows.MapSize = 256;
                shadows.CascadeCount = Cascades;
                shadows.MaxDistance = 20;
            });
            _cachedAtlas = new AtlasCapture(backend);
            _forcedAtlas = new AtlasCapture(backend);
            Cached.Renderer.Pipeline.Add(_cachedAtlas);
            Forced.Renderer.Pipeline.Add(_forcedAtlas);
        }

        public Room Cached { get; }
        public Room Forced { get; }
        public ShadowFeature CachedShadows { get; }
        public ShadowFeature ForcedShadows { get; }

        public void Change(Action<Room> change)
        {
            change(Cached);
            change(Forced);
        }

        public void Configure(Action<ShadowFeature> configure)
        {
            configure(CachedShadows);
            configure(ForcedShadows);
        }

        /// <summary>Renders both; unless the caching renderer's frame is dropped, compares their atlases and images.</summary>
        /// <returns>What the caching renderer kept and redrew.</returns>
        public ShadowCacheStatistics Frame(bool drop = false)
        {
            _cachedDevice.SubmissionsToDrop = drop ? 1 : 0;
            Cached.Renderer.RenderFrame(Cached.Scene);
            var statistics = CachedShadows.CacheStatistics;
            if (drop) return statistics;
            var cachedImage = (byte[])_backend.ReadbackColor(out _, out _).Clone();
            var cachedAtlas = _cachedAtlas.Read();
            var cachedViews = CachedShadows.Views.ToArray();
            Forced.Renderer.RenderFrame(Forced.Scene);
            var forcedImage = (byte[])_backend.ReadbackColor(out _, out _).Clone();
            var forcedAtlas = _forcedAtlas.Read();

            Require(ForcedShadows.CacheStatistics.KeptViews == 0, "The forced renderer kept a view.");
            Require(cachedViews.SequenceEqual(ForcedShadows.Views), "The two renderers planned different views.");
            Require(statistics.KeptViews + statistics.RedrawnViews == cachedViews.Length, $"Views and statistics disagree: {statistics}.");
            foreach (var view in cachedViews)
            {
                var differing = DifferingTexels(cachedAtlas, forcedAtlas, view.Tile);
                Require(differing == 0,
                    $"Light {view.LightIndex} face {view.Face} in {view.Tile}: {differing} texels differ from a forced redraw ({statistics}).");
            }
            Require(cachedImage.SequenceEqual(forcedImage),
                $"The image differs from a forced redraw's in {DifferingBytes(cachedImage, forcedImage)} bytes ({statistics}).");
            return statistics;
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static int DifferingBytes(byte[] a, byte[] b)
        {
            var differing = 0;
            for (var i = 0; i < a.Length; i++)
                if (a[i] != b[i]) differing++;
            return differing;
        }

        private static int DifferingTexels(byte[] cached, byte[] forced, ShadowAtlasTile tile)
        {
            var a = MemoryMarshal.Cast<byte, uint>(cached);
            var b = MemoryMarshal.Cast<byte, uint>(forced);
            var differing = 0;
            for (var y = tile.Y; y < tile.Y + tile.Size; y++)
                for (var x = tile.X; x < tile.X + tile.Size; x++)
                    if (a[(int)(y * AtlasSize + x)] != b[(int)(y * AtlasSize + x)]) differing++;
            return differing;
        }

        public void Dispose()
        {
            Cached.Renderer.Dispose();
            Forced.Renderer.Dispose();
            _cachedAtlas.Release();
            _forcedAtlas.Release();
        }
    }

    /// <summary>Copies the shadow atlas into a buffer after the atlas pass, in every frame it has views.</summary>
    private sealed class AtlasCapture : IRenderFeature
    {
        private readonly IReadbackRenderer _backend;
        private readonly ShaderProgramDesc _program;
        private readonly ComputePipelineHandle _pipeline;
        private readonly BufferHandle _buffer;
        private uint _texels;

        public AtlasCapture(IReadbackRenderer backend)
        {
            _backend = backend;
            _program = ShaderProgramLoader.Load(typeof(ShadowCacheTests).Assembly, "Shaders.shadowAtlasReadback");
            _pipeline = backend.CreateComputePipeline(_program);
            // Room for the largest atlas a test asks for.
            _buffer = backend.CreateBuffer(new BufferDesc("ShadowAtlasReadback", 2048UL * 2048 * sizeof(float),
                BufferUsage.Storage | BufferUsage.CopySrc));
        }

        public FeatureDefinition Definition { get; } = new("test.shadowAtlasCapture", true);
        public FrameRequirements Requires => FrameRequirements.None;
        public void Resize(uint width, uint height) { }

        public byte[] Read() => _backend.ReadbackBuffer(_buffer, 0, (ulong)_texels * sizeof(float));

        public void Setup(in FrameContext frame)
        {
            if (!frame.Blackboard.TryGet(ShadowFrameData.Key, out var shadows) || shadows.Views.Count == 0) return;
            _texels = shadows.AtlasSize * shadows.AtlasSize;
            frame.Graph.AddComputePass("Test.ShadowAtlasReadback", RenderPassEvent.AfterShadows)
                .BindGroup(0, "ShadowAtlasReadbackGroup", ShaderPrograms.FindGroup(_program, 0),
                [
                    GraphBinding.TextureArray(0, shadows.Atlas),
                    GraphBinding.Buffer(1, _buffer, 0, (ulong)_texels * sizeof(float)),
                ])
                .NeverCull()
                .Record(this, static (AtlasCapture self, ref PassRecording pass, int _) =>
                {
                    pass.Encoder.SetComputePipeline(self._pipeline);
                    pass.SetBindGroup(0);
                    pass.Encoder.Dispatch(new DispatchCommand((self._texels + 63) / 64, 1, 1));
                }, 0);
        }

        public void Release()
        {
            _backend.DestroyComputePipeline(_pipeline);
            _backend.DestroyBuffer(_buffer);
        }

        // The renderer disposes its features; the device resources outlive it until the test releases them.
        public void Dispose() { }
    }

    /// <summary>A floor, a door and a pillar, an alpha-masked card, under a sun, a spot light and a point light.</summary>
    private sealed class Room
    {
        public required PbrRenderer Renderer { get; init; }
        public required PbrScene Scene { get; init; }
        public required PbrMesh Box { get; init; }
        public required PbrInstance Door { get; init; }
        public required PbrInstance Pillar { get; init; }
        public required PbrInstance Card { get; init; }
        public required PbrInstance Skinned { get; init; }
        public required int MaskedCard { get; init; }
        public required int FlippedCard { get; init; }
        public required int FadedCard { get; init; }
        public PbrLight Spot => Scene.Lights[^2];
        public PbrLight Point => Scene.Lights[^1];

        public static Room Build(PbrRenderer pbr)
        {
            var (vertices, indices) = Procedural.UnitCube();
            var grey = pbr.Materials.AddDefaultMaterial(new Vector4(0.7f, 0.7f, 0.7f, 1), roughness: 1);
            var box = new PbrMesh([pbr.UploadPrimitive(vertices, indices, grey)]);
            int Card(Vector4 color, bool leftOpaque) => pbr.Materials.AddMaterial(
                new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = color, RoughnessFactor = 1 },
                new PbrMaterialTextures { BaseColor = HalfOpaque(leftOpaque) });
            var masked = Card(new Vector4(0.9f, 0.3f, 0.2f, 1), leftOpaque: true);
            var flipped = Card(new Vector4(0.9f, 0.3f, 0.2f, 1), leftOpaque: false);
            var faded = Card(new Vector4(0.9f, 0.3f, 0.2f, 0.2f), leftOpaque: true);
            var card = pbr.UploadPrimitive(CardVertices(), [0, 1, 2, 0, 2, 3], masked);
            var joints = new float[vertices.Length / 12 * 8];
            for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1;
            var skinned = pbr.UploadSkinnedPrimitive(vertices, joints, indices, grey);
            pbr.SetJointPalette(0, [Matrix4x4.Identity]);

            var eye = new Vector3(4, 5, 7);
            var scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    Position = eye,
                    View = PbrMath.LookAt(eye, new Vector3(0, 0.5f, 0), Vector3.UnitY),
                    Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 60),
                },
                Ambient = new PbrAmbient { Sky = new Vector3(0.05f), Equator = new Vector3(0.05f), Ground = new Vector3(0.05f), Flat = true },
                Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            };
            scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(12, 0.1f, 12) * Matrix4x4.CreateTranslation(0, -0.05f, 0) });
            var door = new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(1, 2, 0.15f) * Matrix4x4.CreateTranslation(0.6f, 1, 0) };
            var pillar = new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(0.5f, 1.5f, 0.5f) * Matrix4x4.CreateTranslation(2.5f, 0.75f, 1.5f) };
            var cardInstance = new PbrInstance { Mesh = new PbrMesh([card]), Model = Matrix4x4.CreateTranslation(-1, 0, 1) };
            scene.Instances.Add(door);
            scene.Instances.Add(pillar);
            scene.Instances.Add(cardInstance);
            scene.Lights.Add(new PbrLight
            {
                Direction = Vector3.Normalize(new Vector3(-0.5f, 1, 0.3f)), Intensity = 0.6f, CastsShadows = true,
            });
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Spot, Position = new Vector3(0, 4, 0.5f), Direction = Vector3.UnitY, Range = 10,
                SpotOuterDegrees = 70, Intensity = 14, CastsShadows = true,
            });
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Point, Position = new Vector3(2.5f, 3, 1.5f), Range = 8, Intensity = 10,
                CastsShadows = true, ShadowResolution = 128,
            });
            return new Room
            {
                Renderer = pbr, Scene = scene, Box = box, Door = door, Pillar = pillar, Card = cardInstance,
                Skinned = new PbrInstance
                {
                    Mesh = new PbrMesh([skinned]),
                    Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(-0.5f, 0.25f, -0.5f),
                    JointOffset = 0,
                },
                MaskedCard = masked, FlippedCard = flipped, FadedCard = faded,
            };
        }

        /// <summary>An upright card facing +Z, two metres wide, its u running across it.</summary>
        private static float[] CardVertices() =>
        [
            -1, 0.2f, 0, 0, 0, 1, 0, 1, 1, 0, 0, 1,
            1, 0.2f, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1,
            1, 1.8f, 0, 0, 0, 1, 1, 0, 1, 0, 0, 1,
            -1, 1.8f, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1,
        ];

        /// <summary>A white texture opaque on one half and fully transparent on the other.</summary>
        private static CompressedTextureData HalfOpaque(bool leftOpaque)
        {
            const int width = 64;
            var data = new byte[width * 4];
            for (var x = 0; x < width; x++)
            {
                data[x * 4] = data[x * 4 + 1] = data[x * 4 + 2] = 255;
                data[x * 4 + 3] = (x < width / 2) == leftOpaque ? (byte)255 : (byte)0;
            }
            return new CompressedTextureData(data, width, 1, TextureFormat.Rgba8UnormSrgb, 1, 1, 4,
                [new CompressedTextureMipLevel(width, 1, 0, data.Length, data.Length, 1, width, 1)]);
        }
    }
}
