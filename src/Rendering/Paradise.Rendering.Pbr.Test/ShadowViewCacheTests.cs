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

    private static ShadowRedrawCause? Frame(ShadowViewCache cache, World world, bool submitted = true, int light = 0)
    {
        cache.BeginPlan();
        var tracked = true;
        if (cache.Churning)
        {
            var step = cache.BeginSample(world.Count);
            for (var n = 0; n < world.Count; n += step)
            {
                var i = world.Order[n];
                cache.Sample(world.Instances[i], Box, in world.Models[i]);
            }
            tracked = cache.EndSample();
        }
        if (tracked)
        {
            cache.BeginCasters(world.Count);
            for (var n = 0; n < world.Count; n++)
            {
                var i = world.Order[n];
                cache.AddCaster(world.Instances[i], Box, in world.Models[i]);
            }
            cache.EndCasters();
        }
        var view = Spot with { LightIndex = light };
        var cause = cache.Plan(in view, 0, gpuReaches: false);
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

    /// <summary>The cache makes room for a light slot the first time it has a view, and keeps what it held.</summary>
    [Test]
    public async Task a_light_far_down_the_scene_keeps_its_view()
    {
        var cache = new ShadowViewCache();
        var world = new World();
        const int far = FrameUniformsGpu.MaxSceneLights - 1;
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Unkept);
        await Assert.That(Frame(cache, world, light: far)).IsEqualTo(ShadowRedrawCause.Unkept);
        await Assert.That(Frame(cache, world, light: far)).IsNull();
        world.Models[0] *= Matrix4x4.CreateTranslation(0, 0, 1);
        await Assert.That(Frame(cache, world, light: far)).IsEqualTo(ShadowRedrawCause.Casters);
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
    public async Task a_churn_looks_at_a_sample_alone_and_still_frames_keep_the_view_again()
    {
        var cache = new ShadowViewCache();
        var world = new World();
        Frame(cache, world);
        Frame(cache, world);

        void MoveAll(int from = 0)
        {
            for (var i = from; i < Casters; i++) world.Models[i] *= Matrix4x4.CreateTranslation(0.01f, 0, 0);
        }

        // The first churning frame is compared, and stops at the first changed caster, in front of the light.
        MoveAll();
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Casters);
        await Assert.That(cache.ComparedBoxes).IsEqualTo(1);
        await Assert.That(cache.Churning).IsTrue();
        // Then a frame takes a sample alone, compares nothing and draws the view.
        MoveAll();
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Churn);
        await Assert.That(cache.ComparedBoxes).IsEqualTo(0);
        await Assert.That(cache.Churning).IsTrue();
        // Two frames on, one takes every caster again, still drawing the view, and the one after it compares.
        MoveAll();
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Churn);
        await Assert.That(cache.Churning).IsFalse();
        MoveAll();
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Casters);
        await Assert.That(cache.Churning).IsTrue();
        MoveAll();
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Churn);

        // The first still frame's sample did not change: it takes every caster again, and the next keeps the view.
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Churn);
        await Assert.That(cache.Churning).IsFalse();
        await Assert.That(Frame(cache, world)).IsNull();

        // Changes the light never reaches are all looked at before the view is kept.
        MoveAll(from: Casters / 2);
        await Assert.That(Frame(cache, world)).IsNull();
        await Assert.That(cache.ComparedBoxes).IsEqualTo(Casters);
    }

    [Test]
    public async Task a_frame_that_takes_a_sample_alone_leaves_no_baseline_even_if_the_next_is_not_submitted()
    {
        var cache = new ShadowViewCache();
        var world = new World();
        Frame(cache, world);
        Frame(cache, world);
        for (var i = 0; i < Casters; i++) world.Models[i] *= Matrix4x4.CreateTranslation(0.01f, 0, 0);
        Frame(cache, world);
        await Assert.That(cache.Churning).IsTrue();

        // A sampled frame moves the caster in front of the light and draws the view with it there.
        world.Models[0] *= Matrix4x4.CreateTranslation(0, 0.01f, 0);
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Churn);
        // The next frame's sample did not change, so it takes every caster again, but it is not submitted: what it
        // drew and took counts for nothing, and the frame after it has no tile to keep.
        await Assert.That(Frame(cache, world, submitted: false)).IsEqualTo(ShadowRedrawCause.Churn);
        await Assert.That(cache.Churning).IsFalse();
        await Assert.That(Frame(cache, world)).IsEqualTo(ShadowRedrawCause.Unkept);
        // Only now is there a baseline to keep the view against.
        await Assert.That(Frame(cache, world)).IsNull();
    }

    [Test]
    public async Task a_churn_that_eases_is_found_by_the_next_whole_comparison()
    {
        var cache = new ShadowViewCache();
        var world = new World();
        Frame(cache, world);
        Frame(cache, world);
        for (var i = 0; i < Casters; i++) world.Models[i] *= Matrix4x4.CreateTranslation(0.01f, 0, 0);
        Frame(cache, world);
        await Assert.That(cache.Churning).IsTrue();

        // Only casters behind the light move now: the sample still changes, but a frame takes every caster again
        // two frames on, and the frame after it compares them, keeps the view and ends the churn.
        ShadowRedrawCause? cause = ShadowRedrawCause.Churn;
        var frames = 0;
        while (cause is not null && frames++ < 40)
        {
            for (var i = Casters / 2; i < Casters; i++) world.Models[i] *= Matrix4x4.CreateTranslation(0.01f, 0, 0);
            cause = Frame(cache, world);
            if (cause is not null) await Assert.That(cause).IsEqualTo(ShadowRedrawCause.Churn);
        }
        await Assert.That(cause).IsNull();
        await Assert.That(frames).IsLessThanOrEqualTo(3);
        await Assert.That(cache.Churning).IsFalse();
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
            // A churn, its samples and the frames that look again, then still frames that end it.
            for (var frame = 0; frame < 8; frame++)
            {
                for (var i = 0; i < Casters; i++) world.Models[i] *= Matrix4x4.CreateTranslation(0.01f, 0, 0);
                Frame(cache, world);
            }
            Frame(cache, world);
            Frame(cache, world);
        }

        Steps();
        Steps();
        // The fewest bytes of a few windows: an allocation in any step shows in each of them, while a one-off charge
        // to the thread (6840 B once on a loaded Mac, like #454's on loaded CI runners) does not fail a cache that
        // allocates nothing.
        var allocated = long.MaxValue;
        for (var window = 0; window < 3 && allocated != 0; window++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var round = 0; round < 4; round++) Steps();
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        await Assert.That(allocated).IsEqualTo(0L);
    }
}
