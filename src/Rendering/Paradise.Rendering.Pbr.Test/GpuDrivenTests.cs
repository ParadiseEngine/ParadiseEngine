using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class GpuDrivenTests
{
    private const uint Size = 96;

    private sealed class ErrorLog : ILogger
    {
        public ConcurrentQueue<string> Errors { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Errors.Enqueue(formatter(state, exception));
        }
    }

    private static IReadbackRenderer? Backend(ILogger? logger = null)
    {
        try { return TestBackend.CreateHeadless(Size, Size, logger); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    internal sealed record Fixture(PbrScene Scene, PbrMesh Lod, PbrMesh Box, PbrMesh Ground, int CpuInstances);

    /// <summary>A lit, shadowed field of instances at several levels of detail, one mirrored, beside a
    /// dynamic and a blended instance that stay on the CPU path.</summary>
    internal static Fixture Scene(PbrRenderer pbr)
    {
        var (vertices, indices) = Procedural.UnitCube();
        PbrPrimitive Upload(Vector4 color, bool doubleSided = true, bool blend = false, bool dynamic = false) =>
            pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(new PbrMaterialDesc
            {
                Name = "gpuDriven",
                BaseColorFactor = color,
                RoughnessFactor = 0.7f,
                DoubleSided = doubleSided,
                AlphaMode = blend ? PbrAlphaMode.Blend : PbrAlphaMode.Opaque,
            }), dynamic);
        var lod = new PbrMesh([Upload(new Vector4(0.9f, 0.2f, 0.2f, 1))])
        {
            Lods =
            [
                new PbrMeshLod([Upload(new Vector4(0.2f, 0.9f, 0.2f, 1))], 0.3f),
                new PbrMeshLod([Upload(new Vector4(0.2f, 0.2f, 0.9f, 1)), Upload(new Vector4(0.9f, 0.9f, 0.2f, 1))], 0.12f),
            ],
        };
        var box = new PbrMesh([Upload(new Vector4(0.7f, 0.7f, 0.7f, 1), doubleSided: false)]);
        var ground = new PbrMesh([Upload(new Vector4(0.5f, 0.45f, 0.4f, 1))]);
        var eye = new Vector3(0, 3, 4);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, 0, -8), Vector3.UnitY),
                Position = eye,
                Projection = PbrMath.Perspective(1f, 1f, 0.1f, 60f),
            },
            Bloom = new PbrBloom { Enabled = false },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            Ssao = new PbrSsao { Enabled = true },
            ClearColor = new ColorRgba(0, 0, 0, 1),
        };
        // Where the backend has bindless tables, the GPU-driven frames read their materials from records (#604), as few as
        // the fixture's are: automatic would bind their groups.
        scene.Visibility.MaterialRecords = PbrMaterialRecords.On;
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f)),
            Intensity = 3f, CastsShadows = true,
        });
        scene.Instances.Add(new PbrInstance
        {
            Mesh = ground, Model = Matrix4x4.CreateScale(24f, 0.2f, 40f) * Matrix4x4.CreateTranslation(0, -0.7f, -14f),
        });
        for (var row = 0; row < 5; row++)
            for (var column = 0; column < 4; column++)
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = lod,
                    Model = Matrix4x4.CreateRotationY(row * 0.4f + column) * Matrix4x4.CreateScale(0.8f)
                        * Matrix4x4.CreateTranslation((column - 1.5f) * 2.2f, 0, -2f - row * row * 2.5f),
                    Highlight = column == 2 ? 0.3f : 0f,
                });
        scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(-0.6f, 1.2f, 0.6f) * Matrix4x4.CreateTranslation(-1f, 0.2f, -1.5f) });
        scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(0.6f, 1.2f, 0.6f) * Matrix4x4.CreateTranslation(1f, 0.2f, -1.5f) });
        // Above the camera's view, where only the shadow maps see it, and far to one side, where nothing does.
        scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(1.5f) * Matrix4x4.CreateTranslation(0, 9f, -6f) });
        scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateTranslation(-80f, 0, -6f) });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([Upload(new Vector4(0.3f, 0.8f, 0.8f, 1), dynamic: true)]),
            Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(0, 0, -4f) });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([Upload(new Vector4(0.9f, 0.5f, 0.9f, 0.5f), blend: true)]),
            Model = Matrix4x4.CreateScale(0.7f) * Matrix4x4.CreateTranslation(0.5f, 0.3f, -3f) });
        return new Fixture(scene, lod, box, ground, CpuInstances: 2);
    }

    /// <summary>Renders a frame and fails on any validation error it raised: an invalid frame never
    /// reaches the target, so a comparison would pass against the previous image.</summary>
    internal static void Render(IReadbackRenderer backend, PbrRenderer pbr, PbrScene scene)
    {
        TestBackend.PushValidationScope(backend);
        pbr.RenderFrame(scene);
        var scope = TestBackend.PopValidationScope(backend);
        if (!string.IsNullOrEmpty(scope)) throw new InvalidOperationException(scope);
    }

    /// <summary>Fails when more than <paramref name="allowed"/> of the pixels differ by more than <paramref name="tolerance"/> in a channel.</summary>
    internal static void AssertNearlySame(byte[] expected, byte[] actual, int tolerance = 6, double allowed = 0.004)
    {
        var differing = 0;
        for (var i = 0; i < expected.Length; i += 4)
        {
            for (var c = 0; c < 4; c++)
            {
                if (Math.Abs(expected[i + c] - actual[i + c]) <= tolerance) continue;
                differing++;
                break;
            }
        }
        if (differing > expected.Length / 4 * allowed)
            throw new InvalidOperationException($"{differing} of {expected.Length / 4} pixels differ from the CPU path.");
    }

    [Test]
    public async Task gpu_driven_frames_draw_what_the_cpu_path_draws()
    {
        var errors = new ErrorLog();
        using var backend = Backend(errors);
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var fixture = Scene(pbr);
        var scene = fixture.Scene;
        scene.MotionVectors.Enabled = true;
        Render(backend, pbr, scene);
        Render(backend, pbr, scene);
        var cpu = backend.ReadbackColor(out _, out _).ToArray();

        scene.Visibility.GpuDriven = true;
        Render(backend, pbr, scene);
        Render(backend, pbr, scene);
        var gpu = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(string.Join("\n", errors.Errors)).IsEqualTo(string.Empty);
        var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        await Assert.That(feature.Active).IsTrue();
        await Assert.That(feature.InstanceCount).IsEqualTo(scene.Instances.Count - fixture.CpuInstances);
        await Assert.That(pbr.FrameForTest.Opaque.Count).IsEqualTo(1);
        await Assert.That(pbr.FrameForTest.Blend.Count).IsEqualTo(1);
        // Four level primitives, the box in both windings and the ground, then the dynamic and blended draws. Read from
        // their records (#604), the level primitives and the ground are one run, and the single-sided box one a winding.
        await Assert.That(pbr.Pipeline.Find<InstancingFeature>()!.DrawCalls).IsEqualTo(pbr.SupportsMaterialRecords ? 5 : 9);
        await Assert.That(cpu.Count(value => value > 40)).IsGreaterThan(cpu.Length / 4);
        AssertNearlySame(cpu, gpu);

        scene.Visibility.GpuDriven = false;
        Render(backend, pbr, scene);
        await Assert.That(feature.Active).IsFalse();
        await Assert.That(feature.InstanceCount).IsEqualTo(0);
        AssertNearlySame(cpu, backend.ReadbackColor(out _, out _).ToArray(), tolerance: 0, allowed: 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task counted_draws_skip_empty_groups_and_draw_what_one_call_per_group_draws(bool occlusion)
    {
        using var backend = Backend();
        if (backend is null) return;
        if (!backend.SupportsMultiDrawIndirectCount)
        {
            Skip.Test("The backend has no indirect count draws.");
            return;
        }
        IReadbackRenderer reference;
        try { reference = TestBackend.CreateHeadlessBaseline(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No baseline backend: {error.Message}");
            return;
        }
        using var ownedReference = reference;

        byte[] Draw(IReadbackRenderer target, out GpuDrivenFeature feature, out IReadOnlyList<string> passes)
        {
            using var pbr = new PbrRenderer(target, new FeatureSwitches(), Size, Size);
            var scene = Scene(pbr).Scene;
            scene.Visibility.GpuDriven = true;
            scene.Visibility.OcclusionEnabled = occlusion;
            for (var frame = 0; frame < 3; frame++) Render(target, pbr, scene);
            feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
            passes = [.. pbr.LastPassNames];
            return target.ReadbackColor(out _, out _).ToArray();
        }

        var counted = Draw(backend, out var countedFeature, out var countedPasses);
        var expected = Draw(reference, out var referenceFeature, out var referencePasses);
        await Assert.That(countedFeature.CountedDraws).IsTrue();
        await Assert.That(referenceFeature.CountedDraws).IsFalse();
        await Assert.That(countedPasses).Contains("GpuDriven.Count");
        await Assert.That(countedPasses.Contains("GpuDriven.CountOcclusion")).IsEqualTo(occlusion);
        await Assert.That(referencePasses.Any(name => name.StartsWith("GpuDriven.Count", StringComparison.Ordinal))).IsFalse();
        await Assert.That(expected.Count(value => value > 40)).IsGreaterThan(expected.Length / 4);
        AssertNearlySame(expected, counted);
    }

    [Test]
    public async Task without_indirect_first_instance_the_frame_stays_on_the_cpu_path()
    {
        using var backend = Backend();
        if (backend is null) return;
        var recording = new RecordingRenderer(backend) { HideIndirectFirstInstance = true };
        using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr).Scene;
        scene.Visibility.GpuDriven = true;
        Render(backend, pbr, scene);
        await Assert.That(pbr.Pipeline.Find<GpuDrivenFeature>()!.Active).IsFalse();
        await Assert.That(pbr.FrameForTest.GpuInstances.Count).IsEqualTo(0);
        await Assert.That(pbr.LastPassNames.Any(name => name.StartsWith("GpuDriven.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task instances_keep_their_slots_and_only_changed_slots_upload()
    {
        using var backend = Backend();
        if (backend is null) return;
        var recording = new RecordingRenderer(backend);
        using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Size, Size);
        var fixture = Scene(pbr);
        var scene = fixture.Scene;
        scene.Visibility.GpuDriven = true;
        var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        Render(backend, pbr, scene);
        var gpuInstances = scene.Instances.Count - fixture.CpuInstances;
        await Assert.That(feature.UploadedInstances).IsEqualTo(gpuInstances);
        var slots = scene.Instances.Select(instance => feature.Scene.SlotOf(instance)).ToArray();

        recording.RecordBufferUpdates = true;
        Render(backend, pbr, scene);
        await Assert.That(feature.UploadedInstances).IsEqualTo(0);
        await Assert.That(recording.BufferUpdates.Count(update => update.Buffer == feature.Scene.DrawBuffer)).IsEqualTo(0);

        // A move uploads that slot alone, and a change of level keeps the instance in its slot.
        recording.BufferUpdates.Clear();
        var moved = scene.Instances[3];
        moved.Model = Matrix4x4.CreateTranslation(0, 0, -45f);
        Render(backend, pbr, scene);
        await Assert.That(feature.UploadedInstances).IsEqualTo(1);
        var drawUploads = recording.BufferUpdates.Where(update => update.Buffer == feature.Scene.DrawBuffer).ToArray();
        await Assert.That(drawUploads.Sum(update => update.Data.Length)).IsEqualTo(Marshal.SizeOf<DrawUniformsGpu>());
        await Assert.That(LodStates(backend, feature.Scene)[feature.Scene.SlotOf(moved)] & 0xFF).IsEqualTo(2u);
        await Assert.That(scene.Instances.Select(instance => feature.Scene.SlotOf(instance))).IsEquivalentTo(slots);

        // Removing an instance frees its slot for the next one; the rest stay where they are.
        var removed = scene.Instances[5];
        scene.Instances.RemoveAt(5);
        Render(backend, pbr, scene);
        await Assert.That(feature.Scene.SlotOf(removed)).IsEqualTo(-1);
        await Assert.That(feature.InstanceCount).IsEqualTo(gpuInstances - 1);
        var added = new PbrInstance { Mesh = fixture.Box, Model = Matrix4x4.CreateTranslation(0, 0, -6f) };
        scene.Instances.Add(added);
        Render(backend, pbr, scene);
        await Assert.That(feature.Scene.SlotOf(added)).IsEqualTo(slots[5]);
        await Assert.That(feature.InstanceCount).IsEqualTo(gpuInstances);
        Render(backend, pbr, scene);
        await Assert.That(feature.UploadedInstances).IsEqualTo(0);
    }

    [Test]
    public async Task world_bounds_follow_moves_that_grow_and_shrink_them_and_removals()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var fixture = Scene(pbr);
        var scene = fixture.Scene;
        scene.Visibility.GpuDriven = true;
        var store = pbr.Pipeline.Find<GpuDrivenFeature>()!.Scene;

        async Task Check()
        {
            Render(backend, pbr, scene);
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            foreach (var instance in pbr.FrameForTest.GpuInstances)
            {
                var (low, high) = MeshBounds(instance.Mesh);
                for (var c = 0; c < 8; c++)
                {
                    var corner = new Vector3((c & 1) == 0 ? low.X : high.X, (c & 2) == 0 ? low.Y : high.Y, (c & 4) == 0 ? low.Z : high.Z);
                    var world = Vector3.Transform(corner, instance.Model);
                    min = Vector3.Min(min, world);
                    max = Vector3.Max(max, world);
                }
            }
            await Assert.That(store.TryGetWorldBounds(out var storedMin, out var storedMax)).IsTrue();
            await Assert.That(storedMin).IsEqualTo(min);
            await Assert.That(storedMax).IsEqualTo(max);
        }

        await Check().ConfigureAwait(false);
        var far = pbr.FrameForTest.GpuInstances[^1];
        var placed = far.Model;
        far.Model = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(0, 3f, -200f);
        await Check().ConfigureAwait(false);
        far.Model = placed;
        await Check().ConfigureAwait(false);
        scene.Instances.Remove(far);
        await Check().ConfigureAwait(false);
        scene.Instances.Add(far);
        await Check().ConfigureAwait(false);
    }

    /// <summary>Each slot's levels of detail as the GPU left them: the camera's in bits 0-7, the shadow casters' in 8-15.</summary>
    internal static uint[] LodStates(IReadbackRenderer backend, GpuScene store) =>
        MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(store.LodStateBuffer, 0, (ulong)store.SlotCount * sizeof(uint))).ToArray();

    /// <summary>The levels the CPU path's selection picks for <paramref name="instances"/> in the scene's current frame.</summary>
    internal static Dictionary<PbrInstance, LodLevels> ReferenceLevels(LodSelection selection, PbrScene scene, IEnumerable<PbrInstance> instances,
        float viewHeight = Size)
    {
        selection.Begin(scene);
        var viewProjection = PbrMath.ViewProjection(scene.Camera.View, PbrMath.ReverseDepth(scene.Camera.Projection));
        var levels = new Dictionary<PbrInstance, LodLevels>(ReferenceEqualityComparer.Instance);
        foreach (var instance in instances)
            levels[instance] = instance.Mesh.Lods.Length == 0 ? default
                : selection.Select(instance, scene.Lod, viewProjection, scene.Camera.Projection.M22, viewHeight);
        return levels;
    }

    /// <summary>The bounds the GPU culls an instance by: every level's primitives.</summary>
    private static (Vector3 Min, Vector3 Max) MeshBounds(PbrMesh mesh)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var level = 0; level <= mesh.Lods.Length; level++)
            foreach (var primitive in mesh.Level(level))
            {
                min = Vector3.Min(min, primitive.LocalMin);
                max = Vector3.Max(max, primitive.LocalMax);
            }
        return (min, max);
    }

    /// <summary>The CPU reference's frustum test of <paramref name="item"/>'s bounds at every level, with each clip
    /// plane moved out by <paramref name="margin"/> of w: positive keeps what float rounding might keep, negative only
    /// what it cannot drop.</summary>
    internal static bool Inside(PbrInstance item, in Matrix4x4 viewProjection, float margin = 0f)
    {
        var (min, max) = MeshBounds(item.Mesh);
        if (margin == 0f) return Visibility.IntersectsFrustum(min, max, item.Model * viewProjection);
        var transform = item.Model * viewProjection;
        var outside = 63;
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
            var p = Vector4.Transform(new Vector4(corner, 1f), transform);
            var e = MathF.Max(1f, MathF.Abs(p.W)) * margin;
            outside &= (p.X < -p.W - e ? 1 : 0) | (p.X > p.W + e ? 2 : 0) | (p.Y < -p.W - e ? 4 : 0)
                | (p.Y > p.W + e ? 8 : 0) | (p.Z < -e ? 16 : 0) | (p.Z > p.W + e ? 32 : 0);
        }
        return outside == 0;
    }

    /// <summary>Instances within this fraction of w of a clip plane may land on either side of it on the GPU.</summary>
    internal const float FrustumMargin = 1e-3f;

    /// <summary>Checks one view's lists against the CPU reference: in the groups of the level <paramref name="level"/>
    /// picks, every instance <paramref name="viewProjection"/>'s frustum surely keeps, and none it surely drops.</summary>
    internal static async Task AssertViewLists(GpuScene store, uint[] arguments, uint[] lists, int view,
        PbrInstance[] items, Matrix4x4 viewProjection, Func<PbrInstance, int> level, bool shadow = false)
    {
        var order = (shadow ? store.ShadowOrder : store.DrawOrder).ToArray();
        for (var place = 0; place < order.Length; place++)
        {
            var group = order[place];
            uint[] Expected(float margin) => items
                .Where(item => item.Model.GetDeterminant() < 0f == group.Facing.Mirrored)
                .Where(item => Inside(item, viewProjection, margin))
                .Where(item => item.Mesh.Level(level(item)).Contains(group.Primitive))
                .Select(item => (uint)store.SlotOf(item)).Order().ToArray();
            var sure = Expected(-FrustumMargin);
            var possible = Expected(FrustumMargin);
            var record = (view * store.GroupCount + place) * 5;
            await Assert.That(arguments[record]).IsEqualTo(group.Primitive.IndexCount);
            await Assert.That(arguments[record + 1]).IsBetween((uint)sure.Length, (uint)possible.Length);
            var listed = lists.AsSpan((int)arguments[record + 4], (int)arguments[record + 1]).ToArray();
            await Assert.That(listed.Distinct().Count()).IsEqualTo(listed.Length);
            await Assert.That(sure.Except(listed)).IsEmpty();
            await Assert.That(listed.Except(possible)).IsEmpty();
        }
    }

    /// <summary>Reads back every shadow view's records and lists and checks them as <see cref="AssertViewLists"/> does.</summary>
    internal static async Task AssertShadowLists(IReadbackRenderer backend, ShadowFeature shadows, GpuScene store, PbrInstance[] items,
        Func<PbrInstance, int> level)
    {
        var views = shadows.Views.ToArray();
        var arguments = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(shadows.GpuArgumentBuffer, 0,
            (ulong)(views.Length * store.GroupCount) * OcclusionCullingFeature.IndirectStride)).ToArray();
        var lists = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(shadows.GpuVisibleBuffer, 0,
            (ulong)(views.Length * store.VisibleCapacity) * sizeof(uint))).ToArray();
        for (var view = 0; view < views.Length; view++)
            await AssertViewLists(store, arguments, lists, view, items, views[view].Vp, level, shadow: true).ConfigureAwait(false);
    }

    [Test]
    public async Task each_view_lists_the_instances_its_frustum_keeps_in_the_groups_of_their_level()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr).Scene;
        Render(backend, pbr, scene);
        await Assert.That(pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsGreaterThan(0);
        scene.Visibility.GpuDriven = true;
        Render(backend, pbr, scene);
        var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        var store = feature.Scene;
        var items = pbr.FrameForTest.GpuInstances.ToArray();
        var levels = ReferenceLevels(new LodSelection(), scene, items);
        await Assert.That(levels.Values.Select(item => item.Camera).Distinct().Count()).IsEqualTo(3);
        var camera = PbrMath.ViewProjection(scene.Camera.View, PbrMath.ReverseDepth(scene.Camera.Projection));

        var arguments = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(feature.ArgumentBuffer, 0,
            (ulong)store.GroupCount * OcclusionCullingFeature.IndirectStride)).ToArray();
        var lists = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(feature.VisibleBuffer, 0,
            (ulong)store.VisibleCapacity * sizeof(uint))).ToArray();
        await AssertViewLists(store, arguments, lists, GpuDrivenFrameData.CameraView, items,
            camera, item => levels[item].Camera).ConfigureAwait(false);
        await Assert.That(items.Count(item => !Inside(item, camera))).IsGreaterThanOrEqualTo(2);

        var views = shadows.Views.ToArray();
        await Assert.That(views.Length).IsEqualTo(shadows.CascadeCount);
        await AssertShadowLists(backend, shadows, store, items, item => levels[item].Shadow).ConfigureAwait(false);
        // The camera culls a caster the shadow maps still draw.
        await Assert.That(items.Any(item => !Inside(item, camera) && views.Any(view => Inside(item, view.Vp)))).IsTrue();
    }

    [Test]
    public async Task custom_instanced_programs_draw_through_the_gpu_path()
    {
        var errors = new ErrorLog();
        using var backend = Backend(errors);
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var program = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(
            typeof(GpuDrivenTests).Assembly, "Shaders.instancedMaterialFixture"), options: new()
            {
                PreservesMeshBounds = true,
                InstancedVertexEntryPoint = "vertexMainInstanced",
                InstancedFragmentEntryPoint = "fragmentMainInstanced",
            });
        var tint = backend.CreateBufferWithData<Vector4>(new BufferDesc("Tint", 0, BufferUsage.Uniform), [new(0.6f, 0.2f, 0, 0)]);
        try
        {
            var material = pbr.Materials.AddMaterial(new PbrMaterialDesc { Name = "custom", BaseColorFactor = new Vector4(0.2f, 0.4f, 0.7f, 1) },
                default, program, [BindGroupEntryDesc.ForBuffer(7, tint, 0, 16)]);
            var (vertices, indices) = Procedural.UnitCube();
            var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);
            var eye = new Vector3(0, 2, 7);
            var scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY), Position = eye,
                    Projection = PbrMath.Perspective(1f, 1f, 0.1f, 30f),
                },
                Ambient = new PbrAmbient { Sky = new Vector3(0.5f), Flat = true },
            };
            for (var i = 0; i < 6; i++)
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = mesh,
                    Model = Matrix4x4.CreateScale(0.6f, 0.8f + i * 0.03f, 0.5f) * Matrix4x4.CreateTranslation((i % 3 - 1) * 1.4f, 0, i / 3 * -1.5f),
                    Highlight = i * 0.08f,
                });
            Render(backend, pbr, scene);
            var cpu = backend.ReadbackColor(out _, out _).ToArray();
            scene.Visibility.GpuDriven = true;
            Render(backend, pbr, scene);
            await Assert.That(pbr.Pipeline.Find<GpuDrivenFeature>()!.InstanceCount).IsEqualTo(6);
            await Assert.That(string.Join("\n", errors.Errors)).IsEqualTo(string.Empty);
            AssertNearlySame(cpu, backend.ReadbackColor(out _, out _).ToArray());
        }
        finally
        {
            backend.DestroyBuffer(tint);
        }
    }
}
