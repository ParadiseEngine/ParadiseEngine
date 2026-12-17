using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class VisibilityTests
{
    private const uint Size = 128;

    [Test]
    public async Task clip_planes_reject_outside_boxes_and_keep_intersections()
    {
        var projection = PbrMath.Perspective(MathF.PI / 2f, 1f, 0.1f, 10f);
        var extents = new Vector3(0.1f);
        foreach (var center in new[] { new Vector3(4, 0, -2), new Vector3(-4, 0, -2), new Vector3(0, 4, -2),
            new Vector3(0, -4, -2), new Vector3(0, 0, 2), new Vector3(0, 0, -11) })
            await Assert.That(Visibility.IntersectsFrustum(center - extents, center + extents, projection)).IsFalse();
        await Assert.That(Visibility.IntersectsFrustum(new Vector3(-1, -1, -2), new Vector3(1, 1, -1), projection)).IsTrue();
        await Assert.That(Visibility.IntersectsFrustum(new Vector3(-1), new Vector3(1), projection)).IsTrue();
        await Assert.That(Visibility.TryProject(new Vector3(-1), new Vector3(1), PbrMath.ReverseDepth(projection),
            Size, Size, out _, out _)).IsFalse();
    }

    [Test]
    public async Task reversed_depth_keeps_the_clip_volume_and_puts_near_at_one()
    {
        var projection = PbrMath.Perspective(MathF.PI / 2f, 1f, 0.1f, 10f);
        var reversed = PbrMath.ReverseDepth(projection);
        var extents = new Vector3(0.02f);
        foreach (var center in new[] { new Vector3(0, 0, -0.05f), new Vector3(0, 0, -11), new Vector3(4, 0, -2) })
            await Assert.That(Visibility.IntersectsFrustum(center - extents, center + extents, reversed)).IsFalse();
        await Assert.That(Visibility.IntersectsFrustum(new Vector3(-0.5f, -0.5f, -2f), new Vector3(0.5f, 0.5f, -1f), reversed)).IsTrue();

        static float Depth(in Matrix4x4 m, float z)
        {
            var p = Vector4.Transform(new Vector4(0f, 0f, z, 1f), m);
            return p.Z / p.W;
        }
        await Assert.That(Depth(reversed, -0.1f)).IsEqualTo(1f).Within(1e-6f);
        await Assert.That(Depth(reversed, -10f)).IsEqualTo(0f).Within(1e-6f);
        await Assert.That(Depth(reversed, -2f)).IsGreaterThan(Depth(reversed, -3f));

        await Assert.That(Visibility.TryProject(new Vector3(-0.2f, -0.2f, -3f), new Vector3(0.2f, 0.2f, -2f), reversed,
            Size, Size, out _, out var nearest)).IsTrue();
        await Assert.That(nearest).IsGreaterThanOrEqualTo(Depth(reversed, -2f));
    }

    [Test]
    public async Task transformed_boxes_containing_a_visible_point_are_never_rejected()
    {
        var random = new Random(92);
        var projection = PbrMath.Perspective(MathF.PI / 2f, 1f, 0.1f, 50f);
        var witnessed = 0;
        for (var i = 0; i < 2000; i++)
        {
            var min = new Vector3(-0.5f);
            var max = new Vector3(0.5f);
            var transform = Matrix4x4.CreateScale(0.1f + (float)random.NextDouble() * 4f)
                * Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau)
                * Matrix4x4.CreateTranslation((float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 8f - 4f,
                    -(float)random.NextDouble() * 20f) * projection;
            for (var j = 0; j < 8; j++)
            {
                var point = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f);
                var p = Vector4.Transform(new Vector4(point, 1f), transform);
                if (!(p.W > 0f && MathF.Abs(p.X) <= p.W && MathF.Abs(p.Y) <= p.W && p.Z >= 0f && p.Z <= p.W)) continue;
                witnessed++;
                if (!Visibility.IntersectsFrustum(min, max, transform)) throw new InvalidOperationException("Visible witness was culled.");
            }
        }
        await Assert.That(witnessed).IsGreaterThan(1000);
    }

    [Test]
    public async Task the_box_test_keeps_every_box_a_corner_by_corner_test_keeps_and_drops_the_same_ones()
    {
        var random = new Random(506);
        var projection = PbrMath.Perspective(MathF.PI / 3f, 16f / 9f, 0.1f, 200f);
        int kept = 0, dropped = 0, disagreements = 0;
        for (var i = 0; i < 20000; i++)
        {
            var min = new Vector3((float)random.NextDouble() - 1f, (float)random.NextDouble() - 1f, (float)random.NextDouble() - 1f);
            var max = min + new Vector3(0.01f + (float)random.NextDouble() * 2f, 0.01f + (float)random.NextDouble() * 2f, 0.01f + (float)random.NextDouble() * 2f);
            var transform = Matrix4x4.CreateScale(0.1f + (float)random.NextDouble() * 5f, 0.1f + (float)random.NextDouble() * 5f, 0.1f + (float)random.NextDouble() * 5f)
                * Matrix4x4.CreateFromYawPitchRoll((float)random.NextDouble() * MathF.Tau, (float)random.NextDouble() * MathF.Tau, (float)random.NextDouble() * MathF.Tau)
                * Matrix4x4.CreateTranslation((float)random.NextDouble() * 160f - 80f, (float)random.NextDouble() * 80f - 40f, 20f - (float)random.NextDouble() * 240f)
                * (i % 2 == 0 ? projection : PbrMath.ReverseDepth(projection));
            var byCorners = CornerByCorner(min, max, transform);
            var byBox = Visibility.IntersectsFrustum(min, max, transform);
            if (byCorners && !byBox) throw new InvalidOperationException($"Box {min}..{max} was dropped where its corners keep it.");
            if (byCorners != byBox) disagreements++;
            if (byBox) kept++;
            else dropped++;
        }
        await Assert.That(kept).IsGreaterThan(1000);
        await Assert.That(dropped).IsGreaterThan(1000);
        // Only boxes within the tolerance of a plane can differ, the box test keeping them.
        await Assert.That(disagreements).IsLessThan(10);

        static bool CornerByCorner(Vector3 min, Vector3 max, in Matrix4x4 transform)
        {
            var outside = 63;
            for (var i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
                var p = Vector4.Transform(new Vector4(corner, 1f), transform);
                var epsilon = MathF.Max(1f, MathF.Abs(p.W)) * 1e-5f;
                outside &= (p.X < -p.W - epsilon ? 1 : 0) | (p.X > p.W + epsilon ? 2 : 0) | (p.Y < -p.W - epsilon ? 4 : 0)
                    | (p.Y > p.W + epsilon ? 8 : 0) | (p.Z < -epsilon ? 16 : 0) | (p.Z > p.W + epsilon ? 32 : 0);
            }
            return outside == 0;
        }
    }

    [Test]
    public async Task farthest_depth_reduction_preserves_holes_and_partial_edge_tiles()
    {
        var depth = Enumerable.Repeat(0.7f, 17 * 11).ToArray();
        depth[8 * 17 + 16] = 0f;
        var tiles = new float[6];
        Visibility.ReduceDepth(depth, 17, 11, tiles);
        await Assert.That(tiles[5]).IsEqualTo(0f);
        await Assert.That(Visibility.IsOccluded(new Vector4(0, 0, 7, 7), 0.6f, tiles, 3)).IsTrue();
        await Assert.That(Visibility.IsOccluded(new Vector4(16, 8, 16, 10), 0.6f, tiles, 3)).IsFalse();
        await Assert.That(Visibility.IsOccluded(new Vector4(0, 0, 7, 7), 0.7f, tiles, 3)).IsFalse();
    }

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception e) when (e is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {e.Message}");
            return null;
        }
    }

    private static PbrScene Scene(PbrRenderer renderer, bool mask = false, bool dynamic = false)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var material = new PbrMaterialDesc
        {
            Name = "occluder",
            BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, mask ? 0f : 1f),
            RoughnessFactor = 1f,
            EmissiveFactor = new Vector3(0.3f),
            AlphaMode = mask ? PbrAlphaMode.Mask : PbrAlphaMode.Opaque,
        };
        var occluder = new PbrMesh([renderer.UploadPrimitive(vertices, indices, renderer.Materials.AddMaterial(material))]);
        var target = new PbrMesh([renderer.UploadPrimitive(vertices, indices,
            renderer.Materials.AddMaterial(material with { BaseColorFactor = Vector4.One, EmissiveFactor = new Vector3(1, 0, 0), AlphaMode = PbrAlphaMode.Opaque }), dynamic)]);
        var scene = new PbrScene
        {
            Camera = new PbrCamera { View = Matrix4x4.Identity, Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f) },
            Visibility = new PbrVisibility { FrustumEnabled = true, OcclusionEnabled = true },
            Bloom = new PbrBloom { Enabled = false },

            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            ClearColor = new ColorRgba(0, 0, 0, 1),
        };
        scene.Instances.Add(new PbrInstance { Mesh = occluder, Model = Matrix4x4.CreateScale(2f, 2f, 0.25f) * Matrix4x4.CreateTranslation(0, 0, -3) });
        scene.Instances.Add(new PbrInstance { Mesh = target, Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(0, 0, -5) });
        scene.Instances.Add(new PbrInstance { Mesh = target, Model = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(1.9f, 0, -4) });
        scene.Instances.Add(new PbrInstance { Mesh = target, Model = Matrix4x4.CreateTranslation(100, 0, -5) });
        return scene;
    }

    private static uint[] Arguments(IReadbackRenderer backend, OcclusionCullingFeature culling) =>
        MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(culling.IndirectBuffer, 0, (ulong)culling.DrawCount * OcclusionCullingFeature.IndirectStride)).ToArray();

    private static void SamePixels(byte[] expected, byte[] actual)
    {
        if (!expected.AsSpan().SequenceEqual(actual)) throw new InvalidOperationException("Culling changed the rendered image.");
    }

    [Test]
    public async Task gpu_culls_hidden_draws_matches_cpu_reference_and_preserves_pixels()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        var culling = pbr.Pipeline.Find<OcclusionCullingFeature>()!;
        pbr.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        var args = Arguments(backend, culling);
        var bounds = culling.Bounds.ToArray();
        var tiles = MemoryMarshal.Cast<byte, float>(backend.ReadbackBuffer(culling.DepthTiles, 0, culling.DepthTileBytes)).ToArray();
        await Assert.That(args[1]).IsEqualTo(1u);
        await Assert.That(args[6]).IsEqualTo(0u);
        await Assert.That(args[11]).IsEqualTo(1u);
        await Assert.That(args[16]).IsEqualTo(0u);
        for (var i = 0; i < bounds.Length; i++)
        {
            var b = bounds[i];
            var visible = b.Visible != 0 && (b.Projected == 0 || !Visibility.IsOccluded(b.Rectangle, b.Nearest, tiles, culling.TilesX));
            await Assert.That(args[i * 5 + 1]).IsEqualTo(visible ? 1u : 0u);
        }
        await Assert.That(pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(1);
        scene.Visibility.FrustumEnabled = false;
        scene.Visibility.OcclusionEnabled = false;
        pbr.RenderFrame(scene);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
        await Assert.That(pixels.Count(x => x > 0)).IsGreaterThan(pixels.Length / 4);
        await Assert.That(pbr.LastPassNames.Any(x => x.StartsWith("Visibility.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task jittered_temporal_frames_with_fog_and_shadows_match_unculled_frames()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var culled = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        using var reference = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(culled);
        var expected = Scene(reference);
        expected.Visibility.FrustumEnabled = false;
        expected.Visibility.OcclusionEnabled = false;
        foreach (var renderer in new[] { culled, reference })
            renderer.Pipeline.Find<ShadowFeature>()!.MapSize = 512;
        foreach (var item in new[] { scene, expected })
        {
            item.Taa = new PbrTaa { Enabled = true };
            item.Fog = new PbrFog { Enabled = true, Density = 0.03f, MaxDistance = 12f };
            item.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Directional,
                Direction = Vector3.Normalize(new Vector3(1, -1, -1)),
                Intensity = 1f,
                CastsShadows = true,
            });
        }
        for (var frame = 0; frame < 8; frame++)
        {
            scene.Camera.View = expected.Camera.View = Matrix4x4.CreateTranslation(frame * 0.02f, 0, 0);
            if (frame == 4)
                scene.Instances[0].Model = expected.Instances[0].Model = Matrix4x4.CreateTranslation(-4, 0, -3);
            reference.RenderFrame(expected);
            var pixels = backend.ReadbackColor(out _, out _).ToArray();
            culled.RenderFrame(scene);
            SamePixels(pixels, backend.ReadbackColor(out _, out _));
        }
        await Assert.That(culled.LastPassNames).Contains("Taa.Resolve");
        await Assert.That(culled.LastPassNames).Contains("Fog.Froxels.Apply");
        await Assert.That(Arguments(backend, culled.Pipeline.Find<OcclusionCullingFeature>()!)[6]).IsEqualTo(1u);
    }

    [Test]
    public async Task moving_occluder_and_camera_reveals_geometry_in_the_same_frame()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        var culling = pbr.Pipeline.Find<OcclusionCullingFeature>()!;
        pbr.RenderFrame(scene);
        await Assert.That(Arguments(backend, culling)[6]).IsEqualTo(0u);
        scene.Instances[0].Model = Matrix4x4.CreateTranslation(-4, 0, -3);
        scene.Camera.View = Matrix4x4.CreateTranslation(-0.1f, 0.05f, 0);
        pbr.RenderFrame(scene);
        await Assert.That(Arguments(backend, culling)[6]).IsEqualTo(1u);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        scene.Visibility.OcclusionEnabled = false;
        pbr.RenderFrame(scene);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
        scene.Visibility.OcclusionEnabled = true;
        pbr.Switches.Set(PbrFeatures.OcclusionCulling.Id, false);
        pbr.RenderFrame(scene);
        await Assert.That(culling.Active).IsFalse();
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
        pbr.Switches.Set(PbrFeatures.OcclusionCulling.Id, true);
        pbr.RenderFrame(scene);
        await Assert.That(culling.Active).IsTrue();
        await Assert.That(Arguments(backend, culling)[6]).IsEqualTo(1u);
    }

    [Test]
    public async Task alpha_mask_materials_do_not_contribute_occluder_depth()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr, mask: true);
        pbr.RenderFrame(scene);
        await Assert.That(Arguments(backend, pbr.Pipeline.Find<OcclusionCullingFeature>()!)[6]).IsEqualTo(1u);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        scene.Visibility.OcclusionEnabled = false;
        pbr.RenderFrame(scene);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
    }

    [Test]
    public async Task dynamic_geometry_uses_a_visible_fallback_for_stale_upload_bounds()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr, dynamic: true);
        pbr.RenderFrame(scene);
        var args = Arguments(backend, pbr.Pipeline.Find<OcclusionCullingFeature>()!);
        await Assert.That(args[6]).IsEqualTo(1u);
        await Assert.That(args[16]).IsEqualTo(1u);
        await Assert.That(pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(0);
    }

    [Test]
    public async Task invalid_bounds_and_near_plane_crossings_remain_visible()
    {
        var projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f);
        foreach (var (min, max) in new[]
        {
            (new Vector3(float.NaN), Vector3.One),
            (Vector3.One, -Vector3.One),
            (new Vector3(-0.2f, -0.2f, -0.2f), new Vector3(0.2f, 0.2f, -0.05f)),
        })
        {
            await Assert.That(Visibility.IntersectsFrustum(min, max, projection)).IsTrue();
            await Assert.That(Visibility.TryProject(min, max, PbrMath.ReverseDepth(projection), Size, Size, out _, out _)).IsFalse();
        }
    }

    [Test]
    public async Task resize_partial_tiles_and_empty_frames_do_not_reuse_old_arguments()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        var culling = pbr.Pipeline.Find<OcclusionCullingFeature>()!;
        pbr.RenderFrame(scene);
        backend.Resize(131, 117);
        pbr.Resize(131, 117);
        scene.Camera.Projection = PbrMath.Perspective(MathF.PI / 3f, 131f / 117f, 0.1f, 100f);
        pbr.RenderFrame(scene);
        await Assert.That(Arguments(backend, culling)[6]).IsEqualTo(0u);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        scene.Visibility.OcclusionEnabled = false;
        pbr.RenderFrame(scene);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
        scene.Visibility.OcclusionEnabled = true;
        scene.Instances.Clear();
        pbr.RenderFrame(scene);
        await Assert.That(culling.Active).IsFalse();
        await Assert.That(culling.DrawCount).IsEqualTo(0);
        await Assert.That(pbr.LastPassNames.Any(x => x.StartsWith("Visibility.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task absent_bounds_and_skinned_positions_do_not_use_upload_bounds()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        var target = scene.Instances[1].Mesh.Primitives[0];
        var (vertices, indices) = Procedural.UnitCube();
        var jointsWeights = new float[vertices.Length / 12 * 8];
        for (var i = 0; i < jointsWeights.Length / 8; i++) jointsWeights[i * 8 + 4] = 1f;
        var skinned = pbr.UploadSkinnedPrimitive(vertices, jointsWeights, indices, target.MaterialId);
        scene.Instances.Clear();
        scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([target with { LocalMin = default, LocalMax = default }]),
            Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(-0.8f, 0, -3),
        });
        // The palette brings a box from outside the camera into view; its original bounds
        // cannot describe the resulting silhouette.
        scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([skinned]),
            JointOffset = 0,
            Model = Matrix4x4.CreateTranslation(0.8f, -100f, -3),
        });
        pbr.SetJointPalette(0, [Matrix4x4.CreateTranslation(0, 100f, 0)]);
        pbr.RenderFrame(scene);
        var culling = pbr.Pipeline.Find<OcclusionCullingFeature>()!;
        var args = Arguments(backend, culling);
        await Assert.That(args[1]).IsEqualTo(1u);
        await Assert.That(args[6]).IsEqualTo(1u);
        // The box without bounds is never projected; the skinned one is, where its palette puts it.
        await Assert.That(culling.Bounds[0].Projected).IsEqualTo(0u);
        await Assert.That(culling.Bounds[1].Projected).IsEqualTo(1u);
        await Assert.That(pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(0);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        scene.Visibility.FrustumEnabled = false;
        scene.Visibility.OcclusionEnabled = false;
        pbr.RenderFrame(scene);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
        await Assert.That(pixels.Count(x => x > 0)).IsGreaterThan(pixels.Length / 4);
    }

    [Test]
    public async Task transparent_draws_keep_sorting_and_ring_slots_after_culled_opaque_draws()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        var (vertices, indices) = Procedural.UnitCube();
        var material = new PbrMaterialDesc
        {
            Name = "glass",
            BaseColorFactor = new Vector4(0.1f, 0.8f, 0.1f, 0.4f),
            RoughnessFactor = 1f,
            EmissiveFactor = new Vector3(0, 0.5f, 0),
            AlphaMode = PbrAlphaMode.Blend,
        };
        var first = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(material))]);
        var second = new PbrMesh([pbr.UploadPrimitive(vertices, indices,
            pbr.Materials.AddMaterial(material with { EmissiveFactor = new Vector3(0, 0, 0.5f) }))]);
        scene.Instances.Add(new PbrInstance { Mesh = first, Model = Matrix4x4.CreateTranslation(0, 0, -1.5f) });
        scene.Instances.Add(new PbrInstance { Mesh = second, Model = Matrix4x4.CreateTranslation(0.1f, 0, -2f) });
        scene.Instances.Add(new PbrInstance { Mesh = first, Model = Matrix4x4.CreateTranslation(100f, 0, -1.75f) });
        scene.Ssao = new PbrSsao { Enabled = true };
        pbr.RenderFrame(scene);
        await Assert.That(pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(2);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        scene.Visibility.FrustumEnabled = false;
        scene.Visibility.OcclusionEnabled = false;
        pbr.RenderFrame(scene);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
    }

    [Test]
    public async Task frustum_switch_retracts_visibility_and_can_start_disabled()
    {
        using var backend = Backend();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        switches.Set(PbrFeatures.FrustumCulling.Id, false);
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var scene = Scene(pbr);
        scene.Visibility.OcclusionEnabled = false;
        var frustum = pbr.Pipeline.Find<FrustumCullingFeature>()!;
        pbr.RenderFrame(scene);
        await Assert.That(frustum.CulledDrawCount).IsEqualTo(0);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        switches.Set(PbrFeatures.FrustumCulling.Id, true);
        pbr.RenderFrame(scene);
        await Assert.That(frustum.CulledDrawCount).IsEqualTo(1);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
        switches.Set(PbrFeatures.FrustumCulling.Id, false);
        pbr.RenderFrame(scene);
        await Assert.That(frustum.CulledDrawCount).IsEqualTo(0);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
    }


    [Test]
    public async Task custom_displacement_and_fragment_holes_remain_conservative()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        var program = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(VisibilityTests).Assembly, "Shaders.visibilityFixture"));
        var material = new PbrMaterialDesc
        {
            Name = "displaced-cutout",
            BaseColorFactor = new Vector4(0, 0.5f, 0, 1),
            RoughnessFactor = 1f,
            EmissiveFactor = new Vector3(0, 0.3f, 0),
        };
        var (vertices, indices) = Procedural.UnitCube();
        var wall = pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(material, default, program));
        // The vertex shader moves this wall into view, and its fragment stage punches a hole
        // through which the red target must remain visible.
        scene.Instances[0] = new PbrInstance
        {
            Mesh = new PbrMesh([wall]),
            Model = Matrix4x4.CreateScale(2f, 2f, 0.25f) * Matrix4x4.CreateTranslation(0, -4, -3),
        };
        pbr.RenderFrame(scene);
        var args = Arguments(backend, pbr.Pipeline.Find<OcclusionCullingFeature>()!);
        await Assert.That(args[1]).IsEqualTo(1u);
        await Assert.That(args[6]).IsEqualTo(1u);
        await Assert.That(pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(1);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        scene.Visibility.FrustumEnabled = false;
        scene.Visibility.OcclusionEnabled = false;
        pbr.RenderFrame(scene);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
        var center = ((int)Size / 2 * (int)Size + (int)Size / 2) * 4;
        var red = backend.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb ? center + 2 : center;
        await Assert.That(pixels[red]).IsGreaterThan((byte)150);
        await Assert.That(pixels[center + 1]).IsLessThan((byte)100);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task occlusion_culls_inside_instance_batches_as_the_per_draw_results_say(bool firstInstance)
    {
        using var backend = Backend();
        if (backend is null) return;
        var recording = new RecordingRenderer(backend) { HideIndirectFirstInstance = !firstInstance };
        using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        var target = scene.Instances[1].Mesh;
        scene.Instances.RemoveRange(1, scene.Instances.Count - 1);
        // One run of targets: the middle ones behind the wall, the outer ones beside it.
        const int Targets = 9;
        for (var i = 0; i < Targets; i++)
            scene.Instances.Add(new PbrInstance { Mesh = target, Model = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation((i - 4) * 0.75f, 0, -6) });
        pbr.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();

        var grouped = firstInstance && backend.SupportsIndirectFirstInstance;
        var instancing = pbr.Pipeline.Find<InstancingFeature>()!;
        var args = Arguments(backend, pbr.Pipeline.Find<OcclusionCullingFeature>()!);
        var survivors = Enumerable.Range(1, Targets).Where(i => args[i * 5 + 1] != 0).ToArray();
        await Assert.That(pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(0);
        await Assert.That(survivors.Length).IsGreaterThanOrEqualTo(2);
        await Assert.That(survivors.Length).IsLessThan(Targets);
        await Assert.That(instancing.DrawCalls).IsEqualTo(grouped ? 2 : 1 + Targets);
        // Depth priming and the main pass each draw the wall and the batch, or every target, indirectly.
        await Assert.That(recording.LastPresentedFrame.Commands.Count(c => c.Kind == RenderCommandKind.DrawIndexedIndirect))
            .IsEqualTo(2 * (grouped ? 2 : 1 + Targets));

        if (grouped)
        {
            var stride = OcclusionCullingFeature.IndirectStride;
            var batch = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(instancing.CulledBatchArguments, stride, stride)).ToArray();
            await Assert.That(batch).IsEquivalentTo(new[] { target.Primitives[0].IndexCount, (uint)survivors.Length, 0u, 0u, 1u });
            var listed = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(instancing.CulledVisibleBuffer,
                sizeof(uint), (ulong)survivors.Length * sizeof(uint))).ToArray();
            await Assert.That(listed.Order().ToArray()).IsEquivalentTo(survivors.Select(i => (uint)i).ToArray());
        }

        scene.Visibility.OcclusionEnabled = false;
        scene.Instancing = new PbrInstancing { Enabled = false };
        pbr.RenderFrame(scene);
        SamePixels(pixels, backend.ReadbackColor(out _, out _));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task depth_priming_leaves_the_image_unchanged(bool occlusion)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        scene.Visibility.OcclusionEnabled = occlusion;
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional,
            Direction = Vector3.Normalize(new Vector3(1, -1, -1)),
            Intensity = 1f,
            CastsShadows = true,
        });
        // A coplanar twin drawn after the occluder: the first draw keeps winning the equal-depth tie.
        var (vertices, indices) = Procedural.UnitCube();
        var blue = pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            Name = "twin",
            BaseColorFactor = new Vector4(0, 0, 1, 1),
            RoughnessFactor = 1f,
            EmissiveFactor = new Vector3(0, 0, 1),
        });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, blue)]), Model = scene.Instances[0].Model });
        // A custom program that displaces and punches holes is not primed through the stock transform.
        var program = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(VisibilityTests).Assembly, "Shaders.visibilityFixture"));
        var cutout = pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            Name = "displaced-cutout",
            BaseColorFactor = new Vector4(0, 0.5f, 0, 1),
            RoughnessFactor = 1f,
            EmissiveFactor = new Vector3(0, 0.3f, 0),
        }, default, program);
        scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, cutout)]),
            Model = Matrix4x4.CreateScale(1f, 1f, 0.25f) * Matrix4x4.CreateTranslation(-1.5f, -4, -2),
        });

        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastPassNames).Contains("Main.DepthPrime");
        var primed = backend.ReadbackColor(out _, out _).ToArray();
        scene.Visibility.DepthPrimingEnabled = false;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastPassNames).DoesNotContain("Main.DepthPrime");
        SamePixels(backend.ReadbackColor(out _, out _).ToArray(), primed);
        await Assert.That(primed.Count(x => x > 0)).IsGreaterThan(primed.Length / 4);
    }
}
