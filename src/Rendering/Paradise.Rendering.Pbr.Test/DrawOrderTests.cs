using System.Numerics;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary><see cref="PbrInstancing.OrderByProgram"/> (#613): opaque draws ordered by main-pass pipeline, inside the
/// boundaries that regrouping keeps.</summary>
public class DrawOrderTests
{
    private const uint Size = 96;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    /// <summary>One cube mesh for each kind of material that decides whether and where a draw may move.</summary>
    private sealed class Kinds
    {
        public Kinds(PbrRenderer pbr)
        {
            var (vertices, indices) = Procedural.UnitCube();
            int Material(string name, Vector3 color, PbrAlphaMode mode = PbrAlphaMode.Opaque, bool doubleSided = true,
                PbrClearcoat? coat = null, int program = 0) => pbr.Materials.AddMaterial(new PbrMaterialDesc
                {
                    Name = name, BaseColorFactor = new Vector4(color, mode == PbrAlphaMode.Blend ? 0.5f : 1f), AlphaMode = mode,
                    DoubleSided = doubleSided, Clearcoat = coat,
                }, default, program);
            PbrMesh Mesh(int material) => new([pbr.UploadPrimitive(vertices, indices, material)]);
            Stock = Mesh(Material("stock", new Vector3(0.2f, 0.7f, 0.3f)));
            Coated = Mesh(Material("coated", new Vector3(0.8f, 0.2f, 0.2f), coat: new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.1f }));
            SingleSided = Mesh(Material("single-sided", new Vector3(0.2f, 0.3f, 0.8f), doubleSided: false));
            Masked = Mesh(Material("masked", new Vector3(0.7f, 0.7f, 0.2f), PbrAlphaMode.Mask));
            Blended = Mesh(Material("blended", new Vector3(0.3f, 0.7f, 0.8f), PbrAlphaMode.Blend));
            var fixture = ShaderProgramLoader.Load(typeof(DrawOrderTests).Assembly, "Shaders.surfaceFixture");
            Fixed = Mesh(Material("fixed", new Vector3(0.6f, 0.3f, 0.6f), program: pbr.RegisterMaterialProgram(fixture)));
            Movable = Mesh(Material("movable", new Vector3(0.5f, 0.5f, 0.5f),
                program: pbr.RegisterMaterialProgram(fixture, options: new() { AllowsOpaqueReordering = true })));
            var weights = new float[vertices.Length / 12 * 8];
            for (var v = 0; v < vertices.Length / 12; v++) weights[v * 8 + 4] = 1f;
            Skinned = new PbrMesh([pbr.UploadSkinnedPrimitive(vertices, weights, indices, Stock.Primitives[0].MaterialId)]);
            OtherStock = Mesh(Stock.Primitives[0].MaterialId);
        }

        public PbrMesh Stock { get; }
        /// <summary>The stock program's coated variant: a program of its own.</summary>
        public PbrMesh Coated { get; }
        public PbrMesh SingleSided { get; }
        public PbrMesh Masked { get; }
        public PbrMesh Blended { get; }
        /// <summary>A custom program without <see cref="MaterialProgramOptions.AllowsOpaqueReordering"/>.</summary>
        public PbrMesh Fixed { get; }
        /// <summary>The same custom program registered with <see cref="MaterialProgramOptions.AllowsOpaqueReordering"/>.</summary>
        public PbrMesh Movable { get; }
        /// <summary>The stock material on a skinned vertex stream.</summary>
        public PbrMesh Skinned { get; }
        /// <summary>The stock material on a second upload of the cube, which batches with no draw of <see cref="Stock"/>.</summary>
        public PbrMesh OtherStock { get; }
    }

    /// <summary>The meshes in rows of six small cubes that overlap nowhere, so that no order decides a pixel.</summary>
    private static PbrScene Rows(params PbrMesh[] meshes)
    {
        var eye = new Vector3(0f, 4f, 9f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0f, 0f, -1.5f), Vector3.UnitY),
                Position = eye,
                Projection = PbrMath.Perspective(1f, 1f, 0.1f, 40f),
            },
            ClearColor = new ColorRgba(0, 0, 0, 1),
            Ambient = new PbrAmbient { Sky = new Vector3(0.5f), Flat = true },
        };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.4f)), CastsShadows = true });
        for (var i = 0; i < meshes.Length; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = meshes[i],
                Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation((i % 6 - 2.5f) * 1.2f, 0f, i / 6 * -1.3f),
            });
        return scene;
    }

    /// <summary>The scene's instances in the order the frame's opaque draws came out.</summary>
    private static int[] OpaqueOrder(PbrRenderer pbr, PbrScene scene) =>
        [.. pbr.FrameForTest.Opaque.Select(draw => scene.Instances.IndexOf(draw.Instance))];

    private static int[] BlendOrder(PbrRenderer pbr, PbrScene scene) =>
        [.. pbr.FrameForTest.Blend.Select(draw => scene.Instances.IndexOf(draw.Instance))];

    /// <summary>What selects an instance's main-pass pipeline, as the main pass asks for it.</summary>
    private static (int Program, bool DoubleSided, bool Mirrored, bool Skinned) Pipeline(PbrRenderer pbr, PbrInstance instance)
    {
        var primitive = instance.Mesh.Primitives[0];
        return (pbr.Materials.GetDrawProgramId(primitive.MaterialId), pbr.Materials.IsDoubleSided(primitive.MaterialId),
            instance.Model.GetDeterminant() < 0f, primitive.Skinned);
    }

    private static byte[] Render(PbrRenderer pbr, IReadbackRenderer backend, PbrScene scene)
    {
        pbr.RenderFrame(scene);
        return backend.ReadbackColor(out _, out _).ToArray();
    }

    private static void AssertOrder(int[] actual, params int[] expected)
    {
        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException($"The draws came as {string.Join(' ', actual)}, not as {string.Join(' ', expected)}.");
    }

    private static void AssertSame(byte[] expected, byte[] actual)
    {
        if (expected.AsSpan().SequenceEqual(actual)) return;
        var differences = expected.Zip(actual).Count(pair => pair.First != pair.Second);
        throw new InvalidOperationException($"The image differs in {differences} bytes.");
    }

    [Test]
    public async Task ordering_is_on_by_default_and_needs_draw_preparation()
    {
        using var backend = Backend();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var kinds = new Kinds(pbr);
        var scene = Rows(kinds.Stock, kinds.Coated, kinds.Stock, kinds.Coated);
        await Assert.That(scene.Instancing.OrderByProgram).IsTrue();
        pbr.RenderFrame(scene);
        AssertOrder(OpaqueOrder(pbr, scene), 0, 2, 1, 3);

        scene.Instancing.OrderByProgram = false;
        pbr.RenderFrame(scene);
        AssertOrder(OpaqueOrder(pbr, scene), 0, 1, 2, 3);

        scene.Instancing.OrderByProgram = true;
        switches.Set(PbrFeatures.DrawPreparation.Id, false);
        pbr.RenderFrame(scene);
        AssertOrder(OpaqueOrder(pbr, scene), 0, 1, 2, 3);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task opaque_draws_come_pipeline_by_pipeline_each_in_the_order_it_was_submitted(bool instancing)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var kinds = new Kinds(pbr);
        var scene = Rows(
            kinds.Stock, kinds.Coated, kinds.SingleSided, kinds.Movable, kinds.Skinned, kinds.Stock,
            kinds.Coated, kinds.Stock, kinds.Movable, kinds.SingleSided, kinds.Skinned, kinds.Coated,
            kinds.Stock, kinds.OtherStock, kinds.Coated, kinds.Stock, kinds.SingleSided, kinds.Movable);
        // A mirrored draw winds the other way: another pipeline of the same program.
        scene.Instances[5].Model = Matrix4x4.CreateScale(-1f, 1f, 1f) * scene.Instances[5].Model;
        scene.Instances[15].Model = Matrix4x4.CreateScale(-1f, 1f, 1f) * scene.Instances[15].Model;
        foreach (var instance in scene.Instances) instance.JointOffset = -1;
        scene.Instancing = new PbrInstancing { Enabled = instancing, OrderByProgram = false };
        var unordered = Render(pbr, backend, scene);
        var submitted = Enumerable.Range(0, scene.Instances.Count).ToArray();
        AssertOrder(OpaqueOrder(pbr, scene), submitted);
        var changes = Enumerable.Range(1, submitted.Length - 1)
            .Count(i => Pipeline(pbr, scene.Instances[i]) != Pipeline(pbr, scene.Instances[i - 1]));

        scene.Instancing = new PbrInstancing { Enabled = instancing, OrderByProgram = true };
        var ordered = Render(pbr, backend, scene);
        // Pipelines in the order they first appear, and each one's draws in the order they came.
        var expected = submitted.GroupBy(i => Pipeline(pbr, scene.Instances[i])).SelectMany(group => group).ToArray();
        var pipelines = submitted.Select(i => Pipeline(pbr, scene.Instances[i])).Distinct().Count();
        await Assert.That(pipelines).IsEqualTo(6);
        AssertOrder(OpaqueOrder(pbr, scene), expected);
        await Assert.That(expected.SequenceEqual(submitted)).IsFalse();

        // No two of these cubes overlap, so the order decides no pixel.
        AssertSame(unordered, ordered);
        if (instancing) return;
        // Without batches, which have pipelines of their own, the main pass binds each pipeline once.
        var bound = pbr.LastPathReport.Pipelines(PbrGeometryPass.Main);
        await Assert.That(bound).IsEqualTo(new PbrPipelineCounts(pipelines, 0));
        await Assert.That(changes + 1).IsGreaterThan(pipelines);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task masked_blended_and_unreorderable_draws_keep_their_order(bool regroup)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var kinds = new Kinds(pbr);
        var scene = Rows(
            kinds.Coated, kinds.Stock, kinds.Blended, kinds.Coated,     // 0 1 (2) 3
            kinds.Masked,                                               // 4: a boundary
            kinds.Stock, kinds.Coated, kinds.Blended, kinds.Stock,      // 5 6 (7) 8
            kinds.Fixed,                                                // 9: a boundary
            kinds.Coated, kinds.Stock, kinds.Masked, kinds.Blended,     // 10 11, 12: a boundary, (13)
            kinds.Stock, kinds.Fixed, kinds.Coated, kinds.Stock);       // 14, 15: a boundary, 16 17
        scene.Instancing = new PbrInstancing { OrderByProgram = false };
        var unordered = Render(pbr, backend, scene);
        AssertOrder(OpaqueOrder(pbr, scene), 0, 1, 3, 4, 5, 6, 8, 9, 10, 11, 12, 14, 15, 16, 17);
        var blended = BlendOrder(pbr, scene);
        AssertOrder([.. blended.Order()], 2, 7, 13);

        scene.Instancing = new PbrInstancing { PackAndRegroup = regroup, OrderByProgram = true };
        var ordered = Render(pbr, backend, scene);
        // Each run between two boundaries is ordered by itself; no draw crosses a masked draw or a custom program's
        // that did not allow it, and those stay where they were.
        AssertOrder(OpaqueOrder(pbr, scene),
            0, 3, 1,
            4,
            5, 8, 6,
            9,
            10, 11,
            12,
            14,
            15,
            16, 17);
        AssertOrder(BlendOrder(pbr, scene), blended);
        AssertSame(unordered, ordered);
        await Assert.That(pbr.FrameForTest.Opaque.Count).IsEqualTo(15);
    }

    [Test]
    public async Task an_ordered_frame_is_the_frame_of_the_same_draws_submitted_in_that_order()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var kinds = new Kinds(pbr);
        var eye = new Vector3(0, 0, 6);
        PbrScene Slabs(params (PbrMesh Mesh, Matrix4x4 Model)[] slabs)
        {
            var scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY), Position = eye,
                    Projection = PbrMath.Perspective(1f, 1f, 0.1f, 30f),
                },
                ClearColor = new ColorRgba(0, 0, 0, 1),
                Ambient = new PbrAmbient { Sky = new Vector3(0.5f), Flat = true },
            };
            foreach (var (mesh, model) in slabs) scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = model });
            return scene;
        }
        // Three slabs with their fronts in one plane: the wide coated one meets a stock one at equal depth on each side,
        // where the slab drawn first keeps the pixel.
        var left = (kinds.Stock, Matrix4x4.CreateScale(1f, 1f, 0.1f) * Matrix4x4.CreateTranslation(-0.75f, 0, 0));
        var wide = (kinds.Coated, Matrix4x4.CreateScale(2f, 0.6f, 0.1f));
        var right = (kinds.Stock, Matrix4x4.CreateScale(1f, 1f, 0.1f) * Matrix4x4.CreateTranslation(0.75f, 0, 0));
        var interleaved = Slabs(left, wide, right);
        interleaved.Instancing.OrderByProgram = false;
        var submitted = Render(pbr, backend, interleaved);

        interleaved.Instancing.OrderByProgram = true;
        var ordered = Render(pbr, backend, interleaved);
        AssertOrder(OpaqueOrder(pbr, interleaved), 0, 2, 1);
        // The right stock slab now comes before the coated one and takes the pixels the two share.
        await Assert.That(submitted.AsSpan().SequenceEqual(ordered)).IsFalse();

        AssertSame(ordered, Render(pbr, backend, Slabs(left, right, wide)));
    }

    [Test]
    public async Task regrouping_keeps_each_programs_groups_together_whether_or_not_ordering_is_asked_for()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var kinds = new Kinds(pbr);
        var scene = Rows(kinds.Stock, kinds.Coated, kinds.OtherStock, kinds.Stock, kinds.Coated, kinds.OtherStock);
        var instancing = pbr.Pipeline.Find<InstancingFeature>()!;

        scene.Instancing = new PbrInstancing { OrderByProgram = false };
        var submitted = Render(pbr, backend, scene);
        AssertOrder(OpaqueOrder(pbr, scene), 0, 1, 2, 3, 4, 5);

        foreach (var order in new[] { false, true })
        {
            scene.Instancing = new PbrInstancing { PackAndRegroup = true, OrderByProgram = order };
            var regrouped = Render(pbr, backend, scene);
            // Programs in the order they first appear, and each one's groups in theirs: the two stock groups, then the coated one.
            AssertOrder(OpaqueOrder(pbr, scene), 0, 3, 2, 5, 1, 4);
            await Assert.That(instancing.DrawCalls).IsEqualTo(3);
            await Assert.That(pbr.LastPathReport.Pipelines(PbrGeometryPass.Main)).IsEqualTo(new PbrPipelineCounts(2, 0));
            AssertSame(submitted, regrouped);
        }
    }

    [Test]
    public async Task a_culled_draw_binds_no_pipeline()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var kinds = new Kinds(pbr);
        var scene = Rows(kinds.Stock, kinds.Coated, kinds.Stock);
        scene.Instancing = new PbrInstancing { Enabled = false, OrderByProgram = false };
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastPathReport.Pipelines(PbrGeometryPass.Main)).IsEqualTo(new PbrPipelineCounts(3, 0));

        // With the coated cube out of view the two stock ones draw through one binding.
        scene.Instances[1].Model = Matrix4x4.CreateTranslation(100f, 0f, 0f);
        pbr.RenderFrame(scene);
        await Assert.That(pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(1);
        await Assert.That(pbr.LastPathReport.Pipelines(PbrGeometryPass.Main)).IsEqualTo(new PbrPipelineCounts(1, 0));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ordering_allocates_nothing(bool regroup)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var kinds = new Kinds(pbr);
        PbrMesh[] turn = [kinds.Stock, kinds.Coated, kinds.SingleSided, kinds.OtherStock, kinds.Masked, kinds.Movable];
        var scene = Rows([.. Enumerable.Range(0, 90).Select(i => turn[i * 7 % turn.Length])]);
        scene.Instancing = new PbrInstancing { PackAndRegroup = regroup, OrderByProgram = true };
        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        var frame = pbr.FrameForTest;

        long Reorder()
        {
            // Reversed, every run between two masked draws has its pipelines in the wrong order.
            frame.Opaque.Reverse();
            var before = GC.GetAllocatedBytesForCurrentThread();
            frame.ReorderOpaque(pbr.Materials, regroup);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Reorder();
        Reorder();
        var allocated = long.MaxValue;
        for (var window = 0; window < 3 && allocated != 0; window++) allocated = Math.Min(allocated, Reorder());
        await Assert.That(allocated).IsEqualTo(0L);
        // What it measured did the work: between two masked draws, no pipeline comes twice.
        var masked = kinds.Masked.Primitives[0].MaterialId;
        var seen = new HashSet<(int, bool, bool, bool)>();
        var last = default((int, bool, bool, bool));
        var changes = 0;
        foreach (var draw in frame.Opaque)
        {
            if (draw.Primitive.MaterialId == masked)
            {
                seen.Clear();
                continue;
            }
            var pipeline = Pipeline(pbr, draw.Instance);
            if (seen.Count > 0 && pipeline == last) continue;
            await Assert.That(seen.Add(pipeline)).IsTrue();
            last = pipeline;
            changes++;
        }
        await Assert.That(changes).IsGreaterThan(30);
    }
}
