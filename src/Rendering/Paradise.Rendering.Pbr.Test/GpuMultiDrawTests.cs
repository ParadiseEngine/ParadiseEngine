using System.Numerics;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class GpuMultiDrawTests
{
    private const uint Size = 96;

    /// <summary>Eight separately uploaded primitives over two materials, so the main pass has runs of groups
    /// that share a material, and sixty instances of them in the GPU-driven path with occlusion and shadows.</summary>
    private static (PbrScene Scene, PbrPrimitive[] Primitives) Scene(PbrRenderer pbr)
    {
        var (vertices, indices) = Procedural.UnitCube();
        int Material(Vector4 color) => pbr.Materials.AddMaterial(new PbrMaterialDesc { Name = "multiDraw", BaseColorFactor = color, RoughnessFactor = 0.6f });
        int[] materials = [Material(new Vector4(0.8f, 0.3f, 0.2f, 1)), Material(new Vector4(0.2f, 0.6f, 0.8f, 1))];
        var primitives = Enumerable.Range(0, 8).Select(i => pbr.UploadPrimitive(vertices, indices, materials[i % 2])).ToArray();
        var eye = new Vector3(0, 4, 6);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, 0, -6), Vector3.UnitY), Position = eye,
                Projection = PbrMath.Perspective(1f, 1f, 0.1f, 60f),
            },
            Visibility = new PbrVisibility { GpuDriven = true, OcclusionEnabled = true },
            MotionVectors = new PbrMotionVectors { Enabled = true },
            Ssao = new PbrSsao { Enabled = true },
            Bloom = new PbrBloom { Enabled = false },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            ClearColor = new ColorRgba(0, 0, 0, 1),
        };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.4f)), Intensity = 2.5f, CastsShadows = true });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([primitives[0]]), Model = Matrix4x4.CreateScale(20f, 0.2f, 30f) * Matrix4x4.CreateTranslation(0, -0.6f, -10f) });
        for (var i = 0; i < 60; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([primitives[i % primitives.Length]]),
                Model = Matrix4x4.CreateRotationY(i * 0.37f) * Matrix4x4.CreateScale(i % 7 == 0 ? -0.5f : 0.5f, 0.5f + i % 3 * 0.2f, 0.5f)
                    * Matrix4x4.CreateTranslation((i % 10 - 4.5f) * 1.3f, 0, -2f - i / 10 * 2.2f),
            });
        return (scene, primitives);
    }

    private static byte[] Render(IRenderer backend, WebGpuRenderer target, out RecordingRenderer recording)
    {
        recording = new RecordingRenderer(backend);
        using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Size, Size);
        var (scene, _) = Scene(pbr);
        for (var frame = 0; frame < 3; frame++) GpuDrivenTests.Render(target, pbr, scene);
        return target.ReadbackColor(out _, out _).ToArray();
    }

    private static int Count(RecordingRenderer recording, RenderCommandKind kind) =>
        recording.LastPresentedFrame.Commands.Count(command => command.Kind == kind);

    [Test]
    public async Task multi_draw_frames_match_the_plain_indirect_path_pixel_for_pixel()
    {
        WebGpuRenderer multi;
        try { multi = WebGpuRenderer.CreateHeadless(new WebGpuRendererOptions { AllowUnsafeApis = true }, Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return;
        }
        using (multi)
        {
            // A property of the adapter, not a missing GPU: Dawn offers multi-draw only behind its unsafe
            // switch, and not at all on Metal.
            if (!multi.SupportsMultiDrawIndirect)
            {
                Skip.Test("This adapter does not offer multi-draw indirect.");
                return;
            }
            WebGpuRenderer plain;
            try { plain = WebGpuRenderer.CreateHeadless(Size, Size); }
            catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
            {
                GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
                return;
            }
            using (plain)
            {
                await Assert.That(plain.SupportsMultiDrawIndirect).IsFalse();
                var expected = Render(plain, plain, out var plainRecording);
                var actual = Render(multi, multi, out var multiRecording);
                await Assert.That(Count(plainRecording, RenderCommandKind.MultiDrawIndexedIndirect)).IsEqualTo(0);
                await Assert.That(Count(multiRecording, RenderCommandKind.MultiDrawIndexedIndirect)).IsGreaterThan(4);
                await Assert.That(Count(multiRecording, RenderCommandKind.DrawIndexedIndirect))
                    .IsLessThan(Count(plainRecording, RenderCommandKind.DrawIndexedIndirect));
                await Assert.That(expected.Count(value => value > 40)).IsGreaterThan(expected.Length / 6);
                GpuDrivenTests.AssertNearlySame(expected, actual, tolerance: 0, allowed: 0);
            }
        }
    }

    [Test]
    public async Task pooled_primitives_share_pages_and_free_their_ranges()
    {
        WebGpuRenderer multi;
        try { multi = WebGpuRenderer.CreateHeadless(new WebGpuRendererOptions { AllowUnsafeApis = true }, Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return;
        }
        using (multi)
        {
            if (!multi.SupportsMultiDrawIndirect)
            {
                Skip.Test("This adapter does not offer multi-draw indirect.");
                return;
            }
            using var pbr = new PbrRenderer(multi, new FeatureSwitches(), Size, Size);
            var (_, primitives) = Scene(pbr);
            await Assert.That(pbr.PooledGeometryPagesForTest).IsEqualTo(1);
            await Assert.That(primitives.Select(primitive => primitive.VertexBuffer).Distinct().Count()).IsEqualTo(1);
            await Assert.That(primitives.Select(primitive => primitive.VertexByteOffset).Distinct().Count()).IsEqualTo(primitives.Length);
            // A released range is reused, and a dynamic stream keeps a buffer of its own.
            var (vertices, indices) = Procedural.UnitCube();
            await Assert.That(pbr.ReleasePrimitive(primitives[3])).IsTrue();
            var reused = pbr.UploadPrimitive(vertices, indices, primitives[3].MaterialId);
            await Assert.That(reused.VertexByteOffset).IsEqualTo(primitives[3].VertexByteOffset);
            await Assert.That(reused.IndexByteOffset).IsEqualTo(primitives[3].IndexByteOffset);
            var dynamic = pbr.UploadPrimitive(vertices, indices, primitives[0].MaterialId, dynamic: true);
            await Assert.That(dynamic.VertexBuffer).IsNotEqualTo(primitives[0].VertexBuffer);
            await Assert.That(dynamic.VertexByteOffset).IsEqualTo(0UL);
            await Assert.That(() => pbr.ReleasePrimitive(primitives[1] with { VertexByteOffset = 0 })).Throws<ArgumentException>();
        }
    }
}
