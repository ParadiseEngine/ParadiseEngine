using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>What <see cref="PbrRenderer"/> reports of the pipelines its frames make the backend build (#522): start-up
/// until the first submitted frame, and each later frame's own.</summary>
public class PipelineReportTests
{
    [Test]
    public async Task start_up_covers_creation_and_the_first_submitted_frame_and_a_new_feature_builds_late()
    {
        var backend = new ResourceTrackingRenderer();
        backend.PipelineCreations.Recording = true;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        var built = backend.PipelineCreations.Count;

        await Assert.That(pbr.StartupPipelines.Count).IsEqualTo(0);
        pbr.RenderFrame(scene);
        var startup = pbr.StartupPipelines;
        await Assert.That(startup.First).IsEqualTo(0L);
        await Assert.That(startup.Count).IsEqualTo((int)backend.PipelineCreations.Count);
        await Assert.That(startup.Count).IsGreaterThan((int)built);
        await Assert.That(pbr.LastFramePipelines.Late).IsFalse();
        await Assert.That(pbr.LastFramePipelines.Pipelines.Count).IsEqualTo(startup.Count - (int)built);

        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastFramePipelines.Late).IsTrue();
        await Assert.That(pbr.LastFramePipelines.Pipelines.Count).IsEqualTo(0);

        scene.Taa.Enabled = true;
        pbr.RenderFrame(scene);
        var late = pbr.LastFramePipelines;
        await Assert.That(late.Late).IsTrue();
        await Assert.That(late.Pipelines.Count).IsGreaterThan(0);
        await Assert.That(late.Pipelines.First).IsEqualTo((long)startup.Count);
        await Assert.That(late.Pipelines.Duration).IsEqualTo(TimeSpan.FromTicks(late.Pipelines.Count));
        var programs = backend.PipelineCreations.RecordsOf(late.Pipelines).ToArray().Select(r => r.Program).ToArray();
        await Assert.That(programs.Length).IsEqualTo(late.Pipelines.Count);
        await Assert.That(programs).Contains("Shaders.taa");
        await Assert.That(pbr.StartupPipelines).IsEqualTo(startup);
    }

    [Test]
    public async Task start_up_lasts_until_a_frame_is_submitted()
    {
        var backend = new ResourceTrackingRenderer { SubmissionsToDrop = 1 };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);

        pbr.RenderFrame(scene);
        await Assert.That(pbr.StartupPipelines.Count).IsEqualTo(0);
        await Assert.That(pbr.LastFramePipelines.Late).IsFalse();

        scene.Taa.Enabled = true;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastFramePipelines.Late).IsFalse();
        await Assert.That(pbr.StartupPipelines.Count).IsEqualTo((int)backend.PipelineCreations.Count);
    }

    private static PbrScene Scene(PbrRenderer pbr)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0, 1, 6), Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = new Vector3(0, 1, 6),
            },
        };
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One))]) });
        return scene;
    }
}
