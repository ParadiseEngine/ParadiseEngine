using System.Numerics;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class PathReportTests
{
    private const uint Size = 64;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    /// <summary>A row of instances, one or more for each reason an instance can have on its own, the GPU-driven ones first.</summary>
    private sealed class ReasonScene : IDisposable
    {
        private readonly IReadbackRenderer _backend;
        private readonly BufferHandle _tint;

        public ReasonScene(IReadbackRenderer backend, PbrRenderer pbr)
        {
            _backend = backend;
            var (vertices, indices) = Procedural.UnitCube();
            int Material(PbrAlphaMode mode = PbrAlphaMode.Opaque) => pbr.Materials.AddMaterial(new PbrMaterialDesc
            {
                Name = $"report{mode}", BaseColorFactor = new Vector4(0.6f, 0.5f, 0.4f, mode == PbrAlphaMode.Opaque ? 1f : 0.5f), AlphaMode = mode,
            });
            PbrMesh Mesh(int material, bool dynamic = false) => new([pbr.UploadPrimitive(vertices, indices, material, dynamic)]);
            var opaque = Material();
            var box = Mesh(opaque);
            var cutout = Mesh(Material(PbrAlphaMode.Mask));
            var blended = Mesh(Material(PbrAlphaMode.Blend));
            var jointsWeights = new float[vertices.Length / 12 * 8];
            for (var v = 0; v < jointsWeights.Length; v += 8) jointsWeights[v + 4] = 1f;
            var skinned = new PbrMesh([pbr.UploadSkinnedPrimitive(vertices, jointsWeights, indices, opaque)]);
            var unbounded = new PbrMesh([box.Primitives[0] with { LocalMin = default, LocalMax = default }]);
            // A coarser level that is blended holds the whole mesh back, and an earlier reason of another level wins.
            var blendedLevel = new PbrMesh(box.Primitives) { Lods = [new PbrMeshLod(blended.Primitives, 0.2f)] };
            var mixedLevels = new PbrMesh(cutout.Primitives) { Lods = [new PbrMeshLod(blended.Primitives, 0.2f)] };
            var deep = new PbrMesh(box.Primitives)
            {
                Lods = [.. Enumerable.Range(0, GpuScene.MaxLevel + 1).Select(level => new PbrMeshLod(box.Primitives, 0.5f * MathF.Pow(0.97f, level)))],
            };
            _tint = backend.CreateBufferWithData<Vector4>(new BufferDesc("Tint", 0, BufferUsage.Uniform), [new(0.6f, 0.2f, 0, 0)]);
            int Custom(MaterialProgramOptions options) => pbr.Materials.AddMaterial(
                new PbrMaterialDesc { Name = "custom", BaseColorFactor = new Vector4(0.2f, 0.4f, 0.7f, 1) }, default,
                pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(GpuDrivenTests).Assembly, "Shaders.instancedMaterialFixture"), options),
                [BindGroupEntryDesc.ForBuffer(7, _tint, 0, 16)]);
            var deforming = Mesh(Custom(new MaterialProgramOptions
            {
                InstancedVertexEntryPoint = "vertexMainInstanced", InstancedFragmentEntryPoint = "fragmentMainInstanced",
            }));
            var notInstanced = Mesh(pbr.Materials.AddMaterial(new PbrMaterialDesc { Name = "plain" }, default,
                pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(VisibilityTests).Assembly, "Shaders.visibilityFixture"),
                    new MaterialProgramOptions { PreservesMeshBounds = true })));

            var eye = new Vector3(0, 3, 9);
            Scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY), Position = eye,
                    Projection = PbrMath.Perspective(1f, 1f, 0.1f, 40f),
                },
            };
            Scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f)), Intensity = 3f, CastsShadows = true,
            });
            void Add(PbrMesh mesh, PbrPathReason reason, bool shadowsOnly = false)
            {
                var x = Scene.Instances.Count % 6 * 1.5f - 3.75f;
                var z = Scene.Instances.Count / 6 * -1.5f;
                Scene.Instances.Add(new PbrInstance
                {
                    Mesh = mesh, ShadowsOnly = shadowsOnly, Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(x, 0, z),
                });
                Expected[reason] = Expected.GetValueOrDefault(reason) + 1;
            }
            Add(box, PbrPathReason.None);
            Add(box, PbrPathReason.None);
            Add(box, PbrPathReason.None);
            Add(new PbrMesh([]), PbrPathReason.NoPrimitives);
            Add(box, PbrPathReason.ShadowsOnly, shadowsOnly: true);
            Add(deep, PbrPathReason.TooManyLevels);
            Add(skinned, PbrPathReason.Skinned);
            Add(Mesh(opaque, dynamic: true), PbrPathReason.DynamicGeometry);
            Add(unbounded, PbrPathReason.MissingBounds);
            Add(deforming, PbrPathReason.Deforming);
            Add(blended, PbrPathReason.Blended);
            Add(blendedLevel, PbrPathReason.Blended);
            Add(mixedLevels, PbrPathReason.Blended);
            Add(cutout, PbrPathReason.Cutout);
            Add(notInstanced, PbrPathReason.NoInstancedProgram);
        }

        public PbrScene Scene { get; }

        /// <summary>Instances by the reason the report must give them in a frame that runs the GPU-driven path.</summary>
        public Dictionary<PbrPathReason, int> Expected { get; } = [];

        public void Dispose() => _backend.DestroyBuffer(_tint);
    }

    [Test]
    public async Task every_instance_gets_the_first_reason_that_holds_it_back()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        using var content = new ReasonScene(backend, pbr);
        var scene = content.Scene;
        scene.Visibility.GpuDriven = true;
        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);

        var report = pbr.LastPathReport;
        await Assert.That(report.GpuDriven).IsTrue();
        foreach (var reason in Enum.GetValues<PbrPathReason>())
            await Assert.That(report.Content(reason).Instances).IsEqualTo(content.Expected.GetValueOrDefault(reason));
        await Assert.That(report.Instances).IsEqualTo(scene.Instances.Count);
        await Assert.That(report.Content(PbrPathReason.None).Instances).IsEqualTo(pbr.Pipeline.Find<GpuDrivenFeature>()!.InstanceCount);
        await Assert.That(report.OffPath.Instances).IsEqualTo(scene.Instances.Count - report.Content(PbrPathReason.None).Instances);
        // A unit cube is twelve triangles; the GPU-driven ones count level 0, the blended instance its one primitive.
        await Assert.That(report.Content(PbrPathReason.None)).IsEqualTo(new PbrContentCounts(3, 3, 36));
        await Assert.That(report.Content(PbrPathReason.Cutout)).IsEqualTo(new PbrContentCounts(1, 1, 12));
        await Assert.That(report.Content(PbrPathReason.ShadowsOnly)).IsEqualTo(new PbrContentCounts(1, 1, 12));
        await Assert.That(report.Content(PbrPathReason.NoPrimitives)).IsEqualTo(new PbrContentCounts(1, 0, 0));
    }

    [Test]
    [Arguments(PbrPathReason.PathOff)]
    [Arguments(PbrPathReason.NoIndirectFirstInstance)]
    [Arguments(PbrPathReason.InstancingOff)]
    public async Task a_frame_without_the_path_gives_every_drawable_instance_its_reason(PbrPathReason reason)
    {
        using var backend = Backend();
        if (backend is null) return;
        var recording = new RecordingRenderer(backend) { HideIndirectFirstInstance = reason == PbrPathReason.NoIndirectFirstInstance };
        using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Size, Size);
        using var content = new ReasonScene(backend, pbr);
        var scene = content.Scene;
        scene.Visibility.GpuDriven = reason != PbrPathReason.PathOff;
        scene.Instancing.Enabled = reason != PbrPathReason.InstancingOff;
        pbr.RenderFrame(scene);

        var report = pbr.LastPathReport;
        await Assert.That(report.GpuDriven).IsFalse();
        var empty = content.Expected[PbrPathReason.NoPrimitives];
        await Assert.That(report.Content(PbrPathReason.NoPrimitives).Instances).IsEqualTo(empty);
        await Assert.That(report.Content(reason).Instances).IsEqualTo(scene.Instances.Count - empty);
        await Assert.That(report.Instances).IsEqualTo(scene.Instances.Count);
        await Assert.That(report.Draws(PbrDrawPath.GpuDriven).Calls).IsEqualTo(0);
        foreach (var pass in Enum.GetValues<PbrGeometryPass>())
            await Assert.That(report.Runs(pass)).IsEqualTo(default(PbrRunCounts));
        foreach (var records in Enum.GetValues<PbrRecordReason>())
            await Assert.That(report.Records(records)).IsEqualTo(default(PbrRecordCounts));
        await Assert.That(report.MaterialRecords).IsFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task draws_by_pass_agree_with_the_features_counters(bool gpuDriven, bool occlusion)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 96, 96);
        var fixture = GpuDrivenTests.Scene(pbr);
        var scene = fixture.Scene;
        scene.MotionVectors.Enabled = true;
        scene.Visibility.GpuDriven = gpuDriven;
        scene.Visibility.OcclusionEnabled = occlusion;
        for (var frame = 0; frame < 3; frame++) GpuDrivenTests.Render(backend, pbr, scene);

        var report = pbr.LastPathReport;
        await Assert.That(report.GpuDriven).IsEqualTo(gpuDriven);
        await Assert.That(report.Draws(PbrGeometryPass.Main).Calls).IsEqualTo(pbr.Pipeline.Find<InstancingFeature>()!.DrawCalls);
        await Assert.That(report.Draws(PbrGeometryPass.Shadows).Calls).IsEqualTo(pbr.Pipeline.Find<ShadowFeature>()!.DrawCalls);
        await Assert.That(report.Draws(PbrGeometryPass.Prepass).Calls).IsEqualTo(pbr.Pipeline.Find<PrepassFeature>()!.DrawCalls);
        foreach (var pass in new[] { PbrGeometryPass.Main, PbrGeometryPass.DepthPrime, PbrGeometryPass.Prepass, PbrGeometryPass.Shadows, PbrGeometryPass.MotionVectors })
            await Assert.That(report.Draws(pass).Calls).IsGreaterThan(0);
        await Assert.That(report.Draws(PbrGeometryPass.OccluderDepth).Calls > 0).IsEqualTo(occlusion && !gpuDriven);
        await Assert.That(report.Draws(PbrDrawPath.GpuDriven).Calls > 0).IsEqualTo(gpuDriven);
        // Calls the GPU sizes are the indirect ones: the GPU-driven path's, and CPU-path occlusion's in the main pass and depth priming.
        var indirect = gpuDriven || occlusion;
        await Assert.That(report.Draws(PbrGeometryPass.Main).IndirectCalls > 0).IsEqualTo(indirect);
        var direct = report.Draws(PbrGeometryPass.Shadows);
        await Assert.That(direct.Triangles).IsGreaterThanOrEqualTo(direct.Instances * 12);
        await Assert.That(report.Draws(PbrGeometryPass.Main, PbrDrawPath.CpuPerDraw).Calls).IsGreaterThan(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task runs_and_their_breaks_account_for_every_group(bool occlusion)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 96, 96);
        var scene = GpuDrivenTests.Scene(pbr).Scene;
        scene.Visibility.GpuDriven = true;
        scene.Visibility.OcclusionEnabled = occlusion;
        for (var frame = 0; frame < 3; frame++) GpuDrivenTests.Render(backend, pbr, scene);

        var report = pbr.LastPathReport;
        var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        var groups = feature.GroupCount;
        var main = report.Runs(PbrGeometryPass.Main);
        await Assert.That(main.Views).IsEqualTo(occlusion ? 2 : 1);
        // Every group draws in the main pass, so each view's runs are its breaks plus one.
        await Assert.That(main.Runs).IsEqualTo(main.Breaks + main.Views);
        await Assert.That(main.Runs).IsLessThanOrEqualTo(groups * main.Views);
        // Each of the fixture's level primitives has a material of its own, which ends a run unless they are read from
        // their records (#604); the box draws in both windings.
        await Assert.That(main.MaterialBreaks > 0).IsEqualTo(!pbr.SupportsMaterialRecords);
        await Assert.That(main.PipelineBreaks).IsGreaterThan(0);
        // Every group's material is read from its record or keeps its bind group for one reason, the backend's where
        // it has no bindless tables.
        await Assert.That(Enum.GetValues<PbrRecordReason>().Sum(reason => report.Records(reason).Groups)).IsEqualTo(groups);
        await Assert.That(report.MaterialRecords).IsEqualTo(pbr.SupportsMaterialRecords);
        await Assert.That(report.Records(pbr.SupportsMaterialRecords ? PbrRecordReason.None : PbrRecordReason.NoBindlessTables).Groups).IsEqualTo(groups);
        var shadows = report.Runs(PbrGeometryPass.Shadows);
        await Assert.That(shadows.Views).IsEqualTo(pbr.Pipeline.Find<ShadowFeature>()!.CascadeCount);
        await Assert.That(shadows.MaterialBreaks).IsEqualTo(0);
        await Assert.That(report.Runs(PbrGeometryPass.Prepass).Views).IsEqualTo(1);
        await Assert.That(report.Runs(PbrGeometryPass.DepthPrime).Views).IsEqualTo(occlusion ? 2 : 1);

        var calls = report.Draws(PbrGeometryPass.Main, PbrDrawPath.GpuDriven).Calls;
        if (feature.CountedDraws) return;
        // Without multi-draw a run is one call per group; with it, one call.
        await Assert.That(calls).IsEqualTo(backend.SupportsMultiDrawIndirect ? main.Runs : groups * main.Views);
    }

    [Test]
    public async Task reading_the_report_allocates_nothing_and_changes_no_frame()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 96, 96);
        var scene = GpuDrivenTests.Scene(pbr).Scene;
        scene.Visibility.GpuDriven = true;
        for (var frame = 0; frame < 3; frame++) GpuDrivenTests.Render(backend, pbr, scene);
        var unread = backend.ReadbackColor(out _, out _).ToArray();
        var calls = pbr.Pipeline.Find<InstancingFeature>()!.DrawCalls;

        _ = pbr.LastPathReport;
        GpuDrivenTests.Render(backend, pbr, scene);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var report = pbr.LastPathReport;
        var again = pbr.LastPathReport;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(again.Draws(PbrGeometryPass.Main)).IsEqualTo(report.Draws(PbrGeometryPass.Main));
        await Assert.That(again.Runs(PbrGeometryPass.Main)).IsEqualTo(report.Runs(PbrGeometryPass.Main));
        await Assert.That(pbr.Pipeline.Find<InstancingFeature>()!.DrawCalls).IsEqualTo(calls);
        GpuDrivenTests.AssertNearlySame(unread, backend.ReadbackColor(out _, out _).ToArray(), tolerance: 0, allowed: 0);
    }

    [Test]
    public async Task pipeline_binds_are_counted_by_pass_with_those_no_draw_follows()
    {
        var pipeline = new PipelineHandle(1, 1);
        var draw = RenderCommand.FromDrawIndexed(new DrawIndexedCommand(36, 1, 0, 0, 0));
        RenderCommand[] commands =
        [
            RenderCommand.FromBeginPass(0),
            RenderCommand.FromSetPipeline(pipeline), draw, draw,
            // Replaced before any draw, as a culled draw's pipeline once was.
            RenderCommand.FromSetPipeline(pipeline),
            RenderCommand.FromSetPipeline(pipeline), draw,
            // Left bound at the pass's end.
            RenderCommand.FromSetPipeline(pipeline),
            RenderCommand.FromEndPass(),
            RenderCommand.FromBeginPass(1),
            RenderCommand.FromSetPipeline(pipeline), RenderCommand.FromDraw(new DrawCommand(3, 1, 0, 0)),
            RenderCommand.FromEndPass(),
            RenderCommand.FromBeginPass(2),
            RenderCommand.FromSetPipeline(pipeline), draw,
            RenderCommand.FromEndPass(),
        ];
        var stream = new RenderCommandStream(commands, default) { PassNames = ["Main", "Shadow.Atlas", "Composite"] };
        var report = default(PbrPathReport);
        PbrRenderer.CountDraws(ref report, stream, gpuDriven: false, occlusionRecords: default);

        await Assert.That(report.Pipelines(PbrGeometryPass.Main)).IsEqualTo(new PbrPipelineCounts(4, 2));
        await Assert.That(report.Pipelines(PbrGeometryPass.Shadows)).IsEqualTo(new PbrPipelineCounts(1, 0));
        await Assert.That(report.Pipelines(PbrGeometryPass.Prepass)).IsEqualTo(default(PbrPipelineCounts));
        await Assert.That(report.Draws(PbrGeometryPass.Main).Calls).IsEqualTo(3);
    }

    [Test]
    public async Task every_geometry_pass_name_maps_to_its_pass()
    {
        await Assert.That(PbrRenderer.GeometryPassOf("Main")).IsEqualTo(PbrGeometryPass.Main);
        await Assert.That(PbrRenderer.GeometryPassOf("Main.Opaque")).IsEqualTo(PbrGeometryPass.Main);
        await Assert.That(PbrRenderer.GeometryPassOf("Main.Blend")).IsEqualTo(PbrGeometryPass.Main);
        await Assert.That(PbrRenderer.GeometryPassOf("Main.DepthPrime")).IsEqualTo(PbrGeometryPass.DepthPrime);
        await Assert.That(PbrRenderer.GeometryPassOf("Main.DepthPrime.Late")).IsEqualTo(PbrGeometryPass.DepthPrime);
        await Assert.That(PbrRenderer.GeometryPassOf("Prepass.DepthNormal")).IsEqualTo(PbrGeometryPass.Prepass);
        await Assert.That(PbrRenderer.GeometryPassOf("Shadow.Atlas")).IsEqualTo(PbrGeometryPass.Shadows);
        await Assert.That(PbrRenderer.GeometryPassOf("MotionVectors.Geometry")).IsEqualTo(PbrGeometryPass.MotionVectors);
        await Assert.That(PbrRenderer.GeometryPassOf("Visibility.OccluderDepth")).IsEqualTo(PbrGeometryPass.OccluderDepth);
        await Assert.That(PbrRenderer.GeometryPassOf("Composite")).IsNull();
        await Assert.That(PbrRenderer.GeometryPassOf("MainMenu")).IsNull();
    }
}
