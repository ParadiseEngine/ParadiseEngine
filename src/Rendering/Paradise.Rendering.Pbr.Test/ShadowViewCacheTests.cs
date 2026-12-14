using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The CPU side of keeping local shadow views (#523): what the per-frame caster comparison marks, and that a
/// warm frame allocates nothing, whether its casters stand still, move, or are added, removed and reordered.</summary>
public class ShadowViewCacheTests
{
    private const int Casters = 256;

    // A spot light at the origin looking down -Z, reaching 10 units.
    private static readonly ShadowView Spot = new(0, 0, new ShadowAtlasTile(0, 0, 256),
        Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY)
            * Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, 1, 0.1f, 10),
        0.01f, 0.1f, 10, new Vector2(0.1f, 10), Perspective: true);

    private static readonly PbrPrimitive Box = new(default, default, 36, 0, 0, 0, -Vector3.One * 0.5f, Vector3.One * 0.5f);

    private static readonly PbrMesh Mesh = new([Box]);

    private sealed class World
    {
        public readonly PbrInstance[] Instances = new PbrInstance[Casters];
        public readonly Matrix4x4[] Models = new Matrix4x4[Casters];
        public readonly int[] Order = new int[Casters];
        public int Count = Casters;

        public World()
        {
            for (var i = 0; i < Casters; i++)
            {
                Instances[i] = new PbrInstance { Mesh = Mesh };
                // Half of them in front of the light, half behind it where it never reaches.
                Models[i] = Matrix4x4.CreateTranslation((i % 16) * 0.2f - 1.6f, (i / 16 % 8) * 0.2f - 0.8f, i < Casters / 2 ? -5 : 5);
                Order[i] = i;
            }
        }
    }

    private static ShadowRedrawCause? Frame(ShadowViewCache cache, World world, bool submitted = true)
    {
        cache.BeginPlan();
        cache.BeginCasters(world.Count);
        for (var n = 0; n < world.Count; n++)
        {
            var i = world.Order[n];
            var center = world.Models[i].Translation;
            cache.AddCaster(world.Instances[i], Box, in world.Models[i], center - Vector3.One * 0.5f, center + Vector3.One * 0.5f);
        }
        cache.EndCasters();
        var cause = cache.Plan(in Spot, 0, gpuReaches: false);
        cache.ResolveCasters();
        if (cause is null && !cache.Keeps(0, out _)) cause = ShadowRedrawCause.Casters;
        cache.EndPlan();
        cache.EndFrame(submitted, recorded: true);
        return cause;
    }

    [Test]
    public async Task casters_that_move_where_the_light_does_not_reach_keep_its_view()
    {
        var cache = new ShadowViewCache();
        var world = new World();
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Unkept);
        await Assert.That(Frame(cache, world)).IsNull();

        world.Models[Casters - 1] *= Matrix4x4.CreateTranslation(0, 0, 1);
        await Assert.That(Frame(cache, world)).IsNull();
        await Assert.That(cache.ComparedBoxes).IsEqualTo(2);

        world.Models[0] *= Matrix4x4.CreateTranslation(0, 0, 1);
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Casters);
        await Assert.That(Frame(cache, world)).IsNull();

        // Leaving the light's reach redraws where it was.
        world.Models[0] = Matrix4x4.CreateTranslation(0, 0, 50);
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Casters);
        await Assert.That(Frame(cache, world)).IsNull();
    }

    [Test]
    public async Task reordered_casters_match_by_identity_and_removed_ones_redraw_where_they_were()
    {
        var cache = new ShadowViewCache();
        var world = new World();
        Frame(cache, world);
        Frame(cache, world);

        Array.Reverse(world.Order);
        await Assert.That(Frame(cache, world)).IsNull();
        await Assert.That(cache.ComparedBoxes).IsEqualTo(0);

        // The last listed is now caster 0, in front of the light.
        world.Count--;
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Casters);
        await Assert.That(cache.ComparedBoxes).IsEqualTo(1);
        world.Count++;
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Casters);
        await Assert.That(Frame(cache, world)).IsNull();
    }

    [Test]
    public async Task a_frame_that_is_not_submitted_counts_for_nothing()
    {
        var cache = new ShadowViewCache();
        var world = new World();
        Frame(cache, world);
        Frame(cache, world);

        world.Models[0] *= Matrix4x4.CreateTranslation(0, 0, 1);
        await Assert.That(Frame(cache, world, submitted: false)).IsEqualTo(ShadowRedrawCause.Casters);
        // Its draw never happened: the view is drawn again, so nothing needs comparing, and the frame drawn
        // becomes the baseline.
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Unkept);
        await Assert.That(cache.ComparedBoxes).IsEqualTo(0);
        await Assert.That(Frame(cache, world)).IsNull();
    }

    [Test]
    public async Task a_churn_stops_comparing_once_every_view_is_reached_and_the_next_still_frame_keeps_them()
    {
        var cache = new ShadowViewCache();
        var world = new World();
        Frame(cache, world);
        Frame(cache, world);

        for (var frame = 0; frame < 3; frame++)
        {
            for (var i = 0; i < Casters; i++) world.Models[i] *= Matrix4x4.CreateTranslation(0.01f, 0, 0);
            await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Casters);
            // The first changed caster is in front of the light: nothing after it is looked at.
            await Assert.That(cache.ComparedBoxes).IsEqualTo(1);
        }
        await Assert.That(Frame(cache, world)).IsNull();
        await Assert.That(cache.ComparedBoxes).IsEqualTo(0);

        // Changes the light never reaches are all looked at before the view is kept.
        for (var i = Casters / 2; i < Casters; i++) world.Models[i] *= Matrix4x4.CreateTranslation(0.01f, 0, 0);
        await Assert.That(Frame(cache, world)).IsNull();
        await Assert.That(cache.ComparedBoxes).IsEqualTo(Casters);
    }

    [Test]
    public async Task warm_frames_allocate_nothing_whatever_their_casters_do()
    {
        var cache = new ShadowViewCache();
        var world = new World();

        void Steps()
        {
            Frame(cache, world);
            for (var i = 0; i < Casters; i += 3) world.Models[i] *= Matrix4x4.CreateTranslation(0.01f, 0, 0);
            Frame(cache, world);
            Array.Reverse(world.Order);
            world.Count = Casters - 7;
            Frame(cache, world);
            world.Count = Casters;
            Frame(cache, world, submitted: false);
            Frame(cache, world);
        }

        Steps();
        Steps();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var round = 0; round < 4; round++) Steps();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0L);
    }
}
