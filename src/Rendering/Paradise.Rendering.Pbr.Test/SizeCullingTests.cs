using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Views leave out what is small on them (#646): the camera by pixels, each shadow view by its own texels, on the
/// CPU path and the GPU-driven path alike.</summary>
public class SizeCullingTests
{
    private static IReadbackRenderer? Backend(uint size)
    {
        try { return TestBackend.CreateHeadless(size, size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    [Test]
    public async Task a_decision_changes_only_once_the_diameter_is_past_the_minimum_by_the_band()
    {
        var rule = SizeCulling.Of(2f, new PbrLod { Hysteresis = 0.1f });
        await Assert.That(rule.Culls(1.99f, null)).IsTrue();
        await Assert.That(rule.Culls(2f, null)).IsFalse();
        await Assert.That(rule.Culls(1.85f, false)).IsFalse();
        await Assert.That(rule.Culls(1.79f, false)).IsTrue();
        await Assert.That(rule.Culls(2.15f, true)).IsTrue();
        await Assert.That(rule.Culls(2.21f, true)).IsFalse();
        await Assert.That(rule.Culls(float.PositiveInfinity, true)).IsFalse();
        foreach (var off in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
            await Assert.That(SizeCulling.Of(off, new PbrLod())).IsEqualTo(default(SizeCulling));
        await Assert.That(default(SizeCulling).Active).IsFalse();
    }

    [Test]
    public async Task a_sphere_covers_its_diameter_at_its_centers_depth_and_never_ends_behind_the_view()
    {
        var projection = PbrMath.Perspective(MathF.PI / 2f, 1f, 0.1f, 100f);
        var scale = LodSelection.PixelScale(projection.M22, 200f);
        // Half the view's height is its depth, so a diameter of 1 at 10 m is a twentieth of 200 pixels.
        await Assert.That(new SizeSphere(new Vector3(0, 0, -10), 0.5f, true, true).Diameter(projection, scale)).IsEqualTo(10f).Within(1e-3f);
        await Assert.That(new SizeSphere(new Vector3(0, 0, 10), 0.5f, true, true).Diameter(projection, scale)).IsEqualTo(float.PositiveInfinity);
        // A cascade's texel: 8 m over 510 texels.
        var cascade = new ShadowView(0, 0, new ShadowAtlasTile(0, 0, 512), PbrMath.LookAt(new Vector3(3, 20, 5), Vector3.Zero, Vector3.UnitZ)
            * PbrMath.OrthographicOffCenter(-4, 4, -4, 4, 1, 50), 8f / 510f, 0, 1, default, Perspective: false);
        await Assert.That(new SizeSphere(Vector3.One, 0.5f, true, true).Diameter(cascade.Vp, ShadowFeature.TexelScale(cascade)))
            .IsEqualTo(510f / 8f).Within(1e-2f);
    }

    [Test]
    public async Task objects_and_views_keep_their_decisions_when_their_places_change()
    {
        var scene = new PbrScene();
        var instances = Enumerable.Range(0, 130).Select(_ => new PbrInstance { Mesh = new PbrMesh([]) }).ToArray();
        var sizes = new ObjectSizes();
        var memory = new ShadowSizeMemory();
        static ShadowView View(int light, int face) => new(light, face, new ShadowAtlasTile(0, 0, 128), Matrix4x4.Identity, 0, 0, 0, default, true);
        var lights = Enumerable.Range(0, 3).Select(_ => new PbrLight()).ToList();
        void Frame(IEnumerable<PbrInstance> present, List<ShadowView> views, List<ShadowView>? held = null)
        {
            sizes.Begin(scene, SizeCulling.Of(1f, scene.Lod), SizeCulling.Of(1f, scene.Lod));
            foreach (var instance in present) sizes.Add(instance, default, Matrix4x4.Identity, 1f);
            sizes.End();
            memory.Plan(views, lights, sizes, held);
        }

        Frame(instances, [View(0, 0), View(1, 0), View(1, 3)]);
        await Assert.That(memory.Was(1, 5)).IsNull();
        memory.BeginView(1, 130);
        memory.Set(5, true);
        memory.Set(7, true);
        memory.Set(7, false);
        memory.Set(129, true);
        memory.EndView(1, 130);
        memory.EndFrame(submitted: false);
        await Assert.That(memory.Was(1, 5)).IsNull();
        memory.EndFrame(submitted: true);

        // The first instance and the first light leave: indices move down by one, and the view is the frame's first.
        lights.RemoveAt(0);
        Frame(instances[1..], [View(0, 0), View(1, 0), View(0, 3)]);
        await Assert.That(sizes.Shifted).IsTrue();
        await Assert.That(sizes.Previous(4)).IsEqualTo(5);
        await Assert.That(memory.IsNew(0)).IsFalse();
        await Assert.That(memory.IsNew(1)).IsTrue();
        await Assert.That(memory.Was(0, 4) is true).IsTrue();
        await Assert.That(memory.Was(0, 128) is true).IsTrue();
        await Assert.That(memory.Was(0, 5) is false).IsTrue();
        await Assert.That(memory.Was(1, 4)).IsNull();
        await Assert.That(memory.Was(2, 4) is false).IsTrue();
        // An object the view does not decide of keeps what it had.
        memory.BeginView(0, 129);
        memory.Set(4, false);
        memory.EndView(0, 129);
        await Assert.That(memory.Was(0, 4) is false && memory.Was(0, 128) is true).IsTrue();
        memory.EndFrame(submitted: true);

        // A view held through a frame that does not draw it keeps its memory, and one held that never had any gets none.
        Frame(instances[1..], [], [View(0, 0), View(1, 2)]);
        await Assert.That(memory.HeldRows.Length).IsEqualTo(1);
        memory.EndFrame(submitted: true);
        Frame(instances[1..], [View(1, 2), View(0, 0)]);
        await Assert.That(memory.HeldRows.Length).IsEqualTo(0);
        await Assert.That(memory.IsNew(0)).IsTrue();
        await Assert.That(memory.Was(1, 128) is true).IsTrue();
        memory.EndFrame(submitted: true);

        // A view that misses a frame starts over, and so does an instance.
        Frame(instances[1..], [View(0, 3)]);
        memory.EndFrame(submitted: true);
        Frame(instances, [View(0, 3), View(0, 0)]);
        await Assert.That(memory.IsNew(1)).IsTrue();
        await Assert.That(memory.Was(1, 5)).IsNull();
        await Assert.That(sizes.Previous(0)).IsEqualTo(-1);
        Frame(instances, [View(0, 3)]);
        await Assert.That(sizes.Shifted).IsFalse();
    }

    /// <summary>A host may give the scene new light objects every frame (<see cref="PbrLight"/>), which are the lights they replace;
    /// one listed twice is two lights.</summary>
    [Test]
    public async Task a_light_replaced_in_its_place_keeps_its_views_decisions()
    {
        var scene = new PbrScene();
        PbrInstance[] instances = [new() { Mesh = new PbrMesh([]) }, new() { Mesh = new PbrMesh([]) }];
        List<PbrLight> lights = [new PbrLight(), new PbrLight { Type = PbrLightType.Point }];
        List<ShadowView> views = [.. new[] { (0, 0), (1, 0), (1, 1) }.Select(view =>
            new ShadowView(view.Item1, view.Item2, new ShadowAtlasTile(0, 0, 128), Matrix4x4.Identity, 0, 0, 0, default, true))];
        var sizes = new ObjectSizes();
        var memory = new ShadowSizeMemory();
        void Frame()
        {
            sizes.Begin(scene, default, SizeCulling.Of(1f, scene.Lod));
            foreach (var instance in instances) sizes.Add(instance, default, Matrix4x4.Identity, 1f);
            sizes.End();
            memory.Plan(views, lights, sizes);
        }
        void Decide(int view, bool small)
        {
            memory.BeginView(view, 2);
            memory.Set(1, small);
            memory.EndView(view, 2);
        }

        Frame();
        Decide(0, false);
        Decide(1, true);
        Decide(2, false);
        memory.EndFrame(submitted: true);
        for (var frame = 0; frame < 3; frame++)
        {
            for (var i = 0; i < lights.Count; i++) lights[i] = lights[i] with { Intensity = frame };
            Frame();
            await Assert.That(memory.IsNew(0) || memory.IsNew(1) || memory.IsNew(2)).IsFalse();
            await Assert.That(memory.Was(0, 1) is false && memory.Was(1, 1) is true && memory.Was(2, 1) is false).IsTrue();
            memory.EndFrame(submitted: true);
        }

        // A light that moves up in the list keeps its own memory, whatever took its place.
        lights = [lights[1], new PbrLight()];
        views = [views[0] with { LightIndex = 0, Face = 0 }, views[0] with { LightIndex = 0, Face = 1 }, views[0] with { LightIndex = 1, Face = 0 }];
        Frame();
        await Assert.That(memory.Was(0, 1) is true && memory.Was(1, 1) is false).IsTrue();
        memory.EndFrame(submitted: true);

        lights[1] = lights[0];
        Frame();
        await Assert.That(memory.RowOf(0)).IsNotEqualTo(memory.RowOf(2));
        await Assert.That(memory.Was(0, 1) is true).IsTrue();
        Decide(2, false);
        memory.EndFrame(submitted: true);
        Frame();
        await Assert.That(memory.Was(0, 1) is true && memory.Was(2, 1) is false).IsTrue();
    }

    [Test]
    public async Task gpu_counts_are_those_of_a_frame_that_counted()
    {
        using var backend = Backend(96);
        if (backend is null) return;
        if (!backend.SupportsIndirectFirstInstance)
        {
            GpuRequirement.Skip("The adapter offers no indirect first instance, so nothing is GPU-driven.");
            return;
        }
        using var field = new Field(backend, 96, gpuDriven: true);
        field.Scene.Visibility.MinScreenPixels = 4f;
        field.Gpu.CountCulled = false;
        GpuDrivenTests.Render(backend, field.Pbr, field.Scene);
        field.Gpu.CountCulled = true;
        await Assert.That(field.Pbr.TryReadGpuCulled(out _)).IsFalse();
        GpuDrivenTests.Render(backend, field.Pbr, field.Scene);
        field.Gpu.CountCulled = false;
        await Assert.That(field.Pbr.TryReadGpuCulled(out var counts)).IsTrue();
        await Assert.That(counts[PbrCullView.Camera, PbrCullReason.Size]).IsGreaterThan(10);
    }

    /// <summary>A field of boxes from centimetres to a metre, under a sun, a spot light and a point light.</summary>
    private sealed class Field : IDisposable
    {
        public PbrRenderer Pbr { get; }
        public PbrScene Scene { get; }
        public ShadowFeature Shadows { get; }
        public GpuDrivenFeature Gpu { get; }
        public Matrix4x4 View { get; }

        public Field(IReadbackRenderer backend, uint size, bool gpuDriven)
        {
            Pbr = new PbrRenderer(backend, new FeatureSwitches(), size, size);
            var (vertices, indices) = Procedural.UnitCube();
            PbrMesh Mesh(Vector4 color) => new([Pbr.UploadPrimitive(vertices, indices, Pbr.Materials.AddDefaultMaterial(color, roughness: 0.8f))]);
            PbrMesh[] meshes = [Mesh(new Vector4(0.9f, 0.3f, 0.2f, 1)), Mesh(new Vector4(0.2f, 0.8f, 0.4f, 1))];
            var eye = new Vector3(0, 2.5f, 6);
            View = PbrMath.LookAt(eye, new Vector3(0, 0, -6), Vector3.UnitY);
            Scene = new PbrScene
            {
                Camera = new PbrCamera { View = View, Position = eye, Projection = PbrMath.Perspective(1f, 1f, 0.1f, 80f) },
                Bloom = new PbrBloom { Enabled = false },
                Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
                Visibility = new PbrVisibility { GpuDriven = gpuDriven },
            };
            Scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f)), Intensity = 2f, CastsShadows = true });
            Scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Spot, Position = new Vector3(-2, 6, 0), Direction = Vector3.UnitY, Range = 12, SpotOuterDegrees = 60,
                Intensity = 12, CastsShadows = true, ShadowResolution = 256,
            });
            Scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Point, Position = new Vector3(2, 2.5f, -3), Range = 10, Intensity = 8, CastsShadows = true, ShadowResolution = 256,
            });
            Scene.Instances.Add(new PbrInstance { Mesh = meshes[0], Model = Matrix4x4.CreateScale(30, 0.2f, 50) * Matrix4x4.CreateTranslation(0, -0.6f, -15) });
            var random = new Random(646);
            for (var i = 0; i < 160; i++)
            {
                var scale = 0.012f * MathF.Pow(60f, (float)random.NextDouble());
                Scene.Instances.Add(new PbrInstance
                {
                    Mesh = meshes[i % 2],
                    Model = Matrix4x4.CreateScale(scale, scale * 0.8f, i % 7 == 0 ? -scale : scale) * Matrix4x4.CreateRotationY(i)
                        * Matrix4x4.CreateTranslation((float)random.NextDouble() * 9f - 4.5f, -0.45f + scale * 0.5f, 4f - (float)random.NextDouble() * 22f),
                    CullWhenSmall = i % 11 != 0,
                });
            }
            Shadows = Pbr.Pipeline.Find<ShadowFeature>()!;
            Shadows.AtlasSize = 2048;
            Shadows.MapSize = 512;
            Shadows.CascadeCount = 3;
            Shadows.MaxDistance = 40;
            Gpu = Pbr.Pipeline.Find<GpuDrivenFeature>()!;
            Gpu.CountCulled = true;
        }

        public void Dispose() => Pbr.Dispose();
    }

    private static uint[] Words(IReadbackRenderer backend, BufferHandle buffer, long count) =>
        MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(buffer, 0, (ulong)count * sizeof(uint))).ToArray();

    /// <summary>Two renderers draw the same frames, one on each path. After each, both must have decided alike for every
    /// instance in the camera's view and in every shadow view, and as a reference that keeps its own memory decides; the
    /// GPU's lists must hold what is left; and the counts and the images must agree.</summary>
    [Test]
    [Arguments(96u)]
    [Arguments(240u)]
    public async Task both_paths_cull_the_same_instances_over_distance_scale_field_of_view_and_height(uint size)
    {
        using var backend = Backend(size);
        if (backend is null) return;
        if (!backend.SupportsIndirectFirstInstance)
        {
            GpuRequirement.Skip("The adapter offers no indirect first instance, so nothing is GPU-driven.");
            return;
        }
        using var cpu = new Field(backend, size, gpuDriven: false);
        using var gpu = new Field(backend, size, gpuDriven: true);
        Field[] fields = [cpu, gpu];
        (string Name, float Dolly, float FieldOfView, float Pixels, float Texels, Action<Field>? Change)[] steps =
        [
            ("off", 0f, 1f, 0f, 0f, null),
            ("on", 0f, 1f, 3f, 4f, null),
            ("steady", 0f, 1f, 3f, 4f, null),
            ("back a little", 0.31f, 1f, 3f, 4f, null),
            ("farther", 2.7f, 1f, 3f, 4f, null),
            ("near again", 2.2f, 1f, 3f, 4f, null),
            ("a scope", 2.2f, 0.31f, 3f, 4f, null),
            ("without it", 2.1f, 1.07f, 3f, 4f, null),
            ("casters grow and shrink", 2.1f, 1.07f, 3f, 4f, f =>
            {
                for (var i = 1; i < 90; i += 2) f.Scene.Instances[i].Model = Matrix4x4.CreateScale(i % 4 == 1 ? 1.11f : 0.93f) * f.Scene.Instances[i].Model;
            }),
            ("an instance leaves and another comes", 1.9f, 1.07f, 3f, 4f, f =>
            {
                f.Scene.Instances.RemoveAt(20);
                f.Scene.Instances.Insert(40, new PbrInstance
                {
                    Mesh = f.Scene.Instances[2].Mesh, Model = Matrix4x4.CreateScale(0.05f) * Matrix4x4.CreateTranslation(1, -0.4f, -2),
                });
            }),
            ("casters shrink", 1.9f, 1.07f, 3f, 4f, f =>
            {
                for (var i = 2; i < 160; i += 3) f.Scene.Instances[i].Model = Matrix4x4.CreateScale(0.94f) * f.Scene.Instances[i].Model;
            }),
            ("the spot light leaves", 1.9f, 1.07f, 3f, 4f, f => f.Scene.Lights.RemoveAt(1)),
            ("casters shrink under the point light", 1.9f, 1.07f, 3f, 4f, f =>
            {
                for (var i = 1; i < 160; i += 3) f.Scene.Instances[i].Model = Matrix4x4.CreateScale(0.95f) * f.Scene.Instances[i].Model;
            }),
            ("exemptions change", 1.9f, 1.07f, 3f, 4f, f =>
            {
                for (var i = 1; i < 60; i++) f.Scene.Instances[i].CullWhenSmall = !f.Scene.Instances[i].CullWhenSmall;
            }),
            ("other minimums", 1.9f, 1.07f, 1.3f, 9f, null),
            ("the camera alone", 1.9f, 1.07f, 2f, 0f, null),
            ("shadows alone, in occlusion", 1.7f, 1.07f, 0f, 3f, f => f.Scene.Visibility.OcclusionEnabled = f.Scene.Visibility.GpuDriven),
            ("both, in occlusion", 1.7f, 1.07f, 3f, 4f, null),
            ("the camera nears, in occlusion", 0.6f, 1.07f, 3f, 4f, null),
            ("off", 0.6f, 1.07f, 0f, 0f, f => f.Scene.Visibility.OcclusionEnabled = false),
        ];
        var reference = new Dictionary<(PbrInstance, int), bool>();
        var smallOnScreen = 0;
        var smallInShadow = 0;
        var held = 0;
        for (var s = 0; s < steps.Length; s++)
        {
            var step = steps[s];
            var images = new byte[2][];
            for (var f = 0; f < 2; f++)
            {
                var scene = fields[f].Scene;
                scene.Camera.View = fields[f].View * Matrix4x4.CreateTranslation(0, 0, -step.Dolly);
                scene.Camera.Projection = PbrMath.Perspective(step.FieldOfView, 1f, 0.1f, 80f);
                scene.Visibility.MinScreenPixels = step.Pixels;
                scene.Visibility.MinShadowTexels = step.Texels;
                step.Change?.Invoke(fields[f]);
                // As a host that animates its lights by replacing them does.
                for (var light = 0; s % 2 == 0 && light < scene.Lights.Count; light++) scene.Lights[light] = scene.Lights[light] with { };
                GpuDrivenTests.Render(backend, fields[f].Pbr, scene);
                images[f] = backend.ReadbackColor(out _, out _).ToArray();
            }
            GpuDrivenTests.AssertNearlySame(images[0], images[1]);

            var store = gpu.Gpu.Scene;
            var states = GpuDrivenTests.LodStates(backend, store);
            var viewProjection = PbrMath.ViewProjection(cpu.Scene.Camera.View, PbrMath.ReverseDepth(cpu.Scene.Camera.Projection));
            var hysteresis = cpu.Scene.Lod.Hysteresis;
            var sizes = cpu.Pbr.FrameForTest.Sizes;
            var decided = new Dictionary<(PbrInstance, int), bool>();
            // Decides instance i's place in a view as the CPU reference does, from what the view decided last frame.
            bool Decide(PbrInstance instance, int key, float diameter, float minimum, bool inside)
            {
                if (minimum == 0f) return false;
                bool? was = reference.TryGetValue((instance, key), out var before) ? before : null;
                if (!inside)
                {
                    decided[(instance, key)] = was ?? false;
                    return false;
                }
                var culled = false;
                if (instance.CullWhenSmall)
                {
                    var edge = minimum * (was is not { } last ? 1f : last ? 1f + hysteresis : 1f - hysteresis);
                    // So close that float rounding, which the GPU does otherwise, may decide it.
                    if (MathF.Abs(diameter - edge) <= edge * 2e-5f)
                        throw new InvalidOperationException($"{step.Name}: a diameter of {diameter} lies on a threshold; move the fixture.");
                    culled = diameter < edge;
                    if (culled != diameter < minimum) held++;
                }
                decided[(instance, key)] = culled;
                return culled;
            }

            var left = 0;
            for (var i = 0; i < cpu.Scene.Instances.Count; i++)
            {
                var instance = cpu.Scene.Instances[i];
                var diameter = LodSelection.ScreenSize(instance.Mesh.Primitives, instance.Model, viewProjection, cpu.Scene.Camera.Projection.M22) * size;
                var expected = Decide(instance, -1, diameter, step.Pixels, inside: true);
                var because = $"{step.Name}: instance {i}, {diameter} pixels";
                await Assert.That(sizes.Active && sizes.Small(i)).IsEqualTo(expected).Because(because);
                await Assert.That((states[store.SlotOf(gpu.Scene.Instances[i])] & (1u << 17)) != 0).IsEqualTo(expected).Because(because);
                if (expected) smallOnScreen++;
                if (!expected && GpuDrivenTests.Inside(instance, viewProjection)) left++;
            }
            var arguments = Words(backend, gpu.Gpu.ArgumentBuffer, store.GroupCount * 5);
            var listed = Enumerable.Range(0, store.GroupCount).Sum(group => (int)arguments[group * 5 + 1]);
            await Assert.That(listed).IsEqualTo(left).Because(step.Name);

            var views = gpu.Shadows.Views;
            await Assert.That(cpu.Shadows.Views.Count).IsEqualTo(views.Count);
            var casters = gpu.Shadows.GpuCasters;
            var words = casters.SmallWordsPerRow;
            var bits = step.Texels > 0f ? Words(backend, casters.SmallBuffer, (long)gpu.Shadows.SizeMemory.RowCount * words) : [];
            var records = Words(backend, gpu.Shadows.GpuArgumentBuffer, (long)views.Count * store.GroupCount * 5);
            for (var v = 0; v < views.Count; v++)
            {
                var view = views[v];
                // The light, not its place in the scene, so that one that leaves takes only its own memory.
                var light = cpu.Scene.Lights[view.LightIndex];
                var key = (int)light.Type * 100 + view.Face;
                left = 0;
                for (var i = 0; i < cpu.Scene.Instances.Count; i++)
                {
                    var instance = cpu.Scene.Instances[i];
                    var inside = GpuDrivenTests.Inside(instance, view.Vp);
                    var (min, max) = (instance.Mesh.Primitives[0].LocalMin, instance.Mesh.Primitives[0].LocalMax);
                    LodSelection.WorldSphere(new Vector4((min + max) * 0.5f, (max - min).Length() * 0.5f), instance.Model, out var center, out var radius, out _);
                    var diameter = new SizeSphere(center, radius, true, true).Diameter(view.Vp, ShadowFeature.TexelScale(view));
                    var expected = Decide(instance, key, diameter, step.Texels, inside);
                    if (step.Texels > 0f)
                    {
                        var because = $"{step.Name}: instance {i}, {diameter} texels in face {view.Face} of light {view.LightIndex}";
                        var remembered = decided[(instance, key)];
                        await Assert.That(cpu.Shadows.SizeMemory.Was(v, i)).IsEqualTo(remembered).Because(because);
                        var slot = store.SlotOf(gpu.Scene.Instances[i]);
                        var word = bits[gpu.Shadows.SizeMemory.RowOf(v) * words + slot / 32];
                        await Assert.That((word >> (slot % 32) & 1) != 0).IsEqualTo(remembered).Because(because);
                    }
                    if (expected) smallInShadow++;
                    if (inside && !expected) left++;
                }
                listed = Enumerable.Range(0, store.GroupCount).Sum(group => (int)records[(v * store.GroupCount + group) * 5 + 1]);
                await Assert.That(listed).IsEqualTo(left).Because($"{step.Name}, view {v}");
            }
            reference = decided;

            // The CPU path counts nothing for the views it kept, so only the camera's counts and the cascades' compare.
            await Assert.That(gpu.Pbr.TryReadGpuCulled(out var onGpu)).IsTrue();
            var onCpu = cpu.Pbr.LastPathReport.Culled;
            foreach (var view in new[] { PbrCullView.Camera, PbrCullView.Cascades })
                foreach (var reason in new[] { PbrCullReason.Frustum, PbrCullReason.Size })
                    await Assert.That(onGpu[view, reason]).IsEqualTo(onCpu[view, reason]).Because($"{step.Name}, {view} by {reason}");
            await Assert.That(onCpu[PbrCullView.Camera, PbrCullReason.Size] > 0).IsEqualTo(step.Pixels > 0f);
            await Assert.That(onGpu[PbrCullView.LocalShadows, PbrCullReason.Size] > 0).IsEqualTo(step.Texels > 0f);
            await Assert.That(gpu.Pbr.LastPathReport.Culled[PbrCullView.Camera, PbrCullReason.Frustum]).IsEqualTo(0);
        }
        await Assert.That(smallOnScreen).IsGreaterThan(100);
        await Assert.That(smallInShadow).IsGreaterThan(100);
        // Hysteresis, and not the minimum, decided some.
        await Assert.That(held).IsGreaterThan(10);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task an_instance_the_camera_leaves_out_still_casts_and_one_a_shadow_leaves_out_still_draws(bool gpuDriven)
    {
        using var backend = Backend(96);
        if (backend is null) return;
        using var field = new Field(backend, 96, gpuDriven);
        var scene = field.Scene;
        (int Camera, int Cascades, int Local) Small()
        {
            GpuDrivenTests.Render(backend, field.Pbr, scene);
            if (!field.Pbr.TryReadGpuCulled(out var counts)) throw new InvalidOperationException("Nothing was counted.");
            if (!gpuDriven) counts = field.Pbr.LastPathReport.Culled;
            return (counts[PbrCullView.Camera, PbrCullReason.Size], counts[PbrCullView.Cascades, PbrCullReason.Size],
                counts[PbrCullView.LocalShadows, PbrCullReason.Size]);
        }

        field.Shadows.ForceRedraw = true;
        await Assert.That(Small()).IsEqualTo((0, 0, 0));
        scene.Visibility.MinScreenPixels = 4f;
        var camera = Small();
        await Assert.That(camera.Camera).IsGreaterThan(10);
        await Assert.That((camera.Cascades, camera.Local)).IsEqualTo((0, 0));
        scene.Visibility.MinScreenPixels = 0f;
        scene.Visibility.MinShadowTexels = 4f;
        var shadows = Small();
        await Assert.That(shadows.Camera).IsEqualTo(0);
        await Assert.That(shadows.Cascades).IsGreaterThan(10);
        await Assert.That(shadows.Local).IsGreaterThan(10);

        // An exempt instance stays everywhere.
        foreach (var instance in scene.Instances) instance.CullWhenSmall = false;
        scene.Visibility.MinScreenPixels = 4f;
        await Assert.That(Small()).IsEqualTo((0, 0, 0));
    }

    [Test]
    public async Task instances_without_bounds_to_trust_stay_and_a_skinned_one_is_measured_by_its_pose()
    {
        const uint size = 64;
        using var backend = Backend(size);
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), size, size);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var box = pbr.UploadPrimitive(vertices, indices, material);
        var weights = new float[vertices.Length / 12 * 8];
        for (var i = 0; i < weights.Length; i += 8) weights[i + 4] = 1f;
        var far = Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateTranslation(0, 0, -10f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera { View = Matrix4x4.Identity, Projection = PbrMath.Perspective(1f, 1f, 0.1f, 50f) },
            Visibility = new PbrVisibility { MinScreenPixels = 2f, FrustumEnabled = false },
        };
        PbrInstance Add(PbrPrimitive primitive, int joints = -1)
        {
            var instance = new PbrInstance { Mesh = new PbrMesh([primitive]), Model = far, JointOffset = joints };
            scene.Instances.Add(instance);
            return instance;
        }
        Add(box);
        Add(pbr.UploadPrimitive(vertices, indices, material, dynamic: true));
        Add(box with { LocalMin = default, LocalMax = default });
        Add(pbr.UploadSkinnedPrimitive(vertices, weights, indices, material), joints: 0);

        bool[] Small()
        {
            GpuDrivenTests.Render(backend, pbr, scene);
            return [.. Enumerable.Range(0, scene.Instances.Count).Select(pbr.FrameForTest.Sizes.Small)];
        }
        pbr.SetJointPalette(0, [Matrix4x4.Identity]);
        await Assert.That(Small()).IsEquivalentTo(new[] { true, false, false, true });
        // The frustum is not tested, so only size left any out.
        var culling = pbr.Pipeline.Find<FrustumCullingFeature>()!;
        await Assert.That((culling.CulledDrawCount, culling.SmallDrawCount)).IsEqualTo((0, 2));
        pbr.SetJointPalette(0, [Matrix4x4.CreateScale(40f)]);
        await Assert.That(Small()).IsEquivalentTo(new[] { true, false, false, false });
        pbr.Switches.Set(PbrFeatures.FrustumCulling.Id, false);
        Small();
        await Assert.That(culling.SmallDrawCount).IsEqualTo(0);
    }

    [Test]
    public async Task warm_frames_that_cull_by_size_allocate_nothing_for_it()
    {
        var scene = new PbrScene();
        var mesh = new PbrMesh([new PbrPrimitive(default, default, 36, 0, 0, 0, new Vector3(-1), Vector3.One)]);
        var instances = Enumerable.Range(0, 500).Select(_ => new PbrInstance { Mesh = mesh }).ToList();
        var sizes = new ObjectSizes();
        var memory = new ShadowSizeMemory();
        var views = Enumerable.Range(0, 12).Select(i => new ShadowView(i / 6, i % 6, new ShadowAtlasTile(0, 0, 128), Matrix4x4.Identity, 0, 0, 0, default, true)).ToList();
        var rule = SizeCulling.Of(1f, scene.Lod);
        List<PbrLight> lights = [new(), new()];
        void Frame(int first)
        {
            sizes.Begin(scene, rule, rule);
            for (var i = first; i < instances.Count; i++) sizes.Add(instances[i], new SizeSphere(default, i, true, true), Matrix4x4.Identity, 0.001f);
            sizes.End();
            memory.Plan(views, lights, sizes);
            for (var v = 0; v < views.Count; v++)
            {
                memory.BeginView(v, sizes.Count);
                for (var i = 0; i < sizes.Count; i++) memory.Set(i, memory.Was(v, i) is not true);
                memory.EndView(v, sizes.Count);
            }
            memory.EndFrame(submitted: true);
        }
        for (var warm = 0; warm < 4; warm++) Frame(warm % 2);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < 4; frame++) Frame(frame % 2);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0);
    }
}
