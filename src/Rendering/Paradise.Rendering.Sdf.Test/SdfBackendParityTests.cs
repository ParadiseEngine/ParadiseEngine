using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>The native Vulkan backend draws the SDF renderer's frames as Dawn does on the same machine.</summary>
/// <remarks>Dawn runs on its Vulkan backend where it has one, so both share the driver and its float rounding.</remarks>
[NotInParallel]
public class SdfBackendParityTests
{
    private const uint Size = 96;
    private const int ChannelTolerance = 1;
    private const int OutlierBasisPoints = 25;

    private static WebGpuRenderer? TryCreateDawn(WebGpuBackend backend)
    {
        try
        {
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadlessWithBackend(backend, Size, Size));
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            return null;
        }
    }

    private static SdfScene LitScene()
    {
        var scene = TestFrame.ParityScene();
        scene.Sky = new SdfSky { AmbientIntensity = 0.4f };
        scene.Tonemap = new SdfTonemap();
        scene.Gi = new SdfGi { Enabled = true, BoundsMin = new Vector3(-3f, -0.5f, -3f), BoundsMax = new Vector3(3f, 3f, 3f) };
        scene.Reflections = new SdfReflections { Enabled = true };
        scene.Fog = new SdfFog { Enabled = true, Density = 0.05f };
        scene.Bloom = new SdfBloom { Enabled = true };
        scene.Fxaa = new SdfFxaa { Enabled = true };
        scene.Lights.Add(new SdfLight { Type = SdfLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f)), Intensity = 2f });
        scene.Lights.Add(new SdfLight { Type = SdfLightType.Point, Position = new Vector3(-1f, 2f, 1.5f), Range = 6f, Intensity = 6f });
        return scene;
    }

    private static byte[] Render(IReadbackRenderer backend, SdfScene scene)
    {
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        for (var i = 0; i < 3; i++) renderer.RenderFrame(scene);
        return backend.ReadbackColor(out _, out _).ToArray();
    }

    [Test]
    public async Task vulkan_traces_the_frames_dawn_traces()
    {
        IReadbackRenderer vulkan;
        try
        {
            vulkan = GpuRequirement.Accept(VulkanRenderer.CreateHeadless(new VulkanRendererOptions(), Size, Size));
        }
        catch (Exception error) when (error is VulkanUnavailableException or DllNotFoundException)
        {
            Skip.Test($"No Vulkan 1.3 device: {error.Message}");
            return;
        }
        using (vulkan)
        {
            using var dawn = TryCreateDawn(WebGpuBackend.Vulkan) ?? TryCreateDawn(WebGpuBackend.Default);
            if (dawn is null)
            {
                GpuRequirement.Skip("No WebGPU adapter to compare against.");
                return;
            }

            foreach (var scene in (SdfScene[])[TestFrame.ParityScene(), LitScene()])
            {
                var expected = Render(dawn, scene);
                var actual = Render(vulkan, scene);
                var differing = 0;
                for (var i = 0; i < expected.Length; i++)
                    if (Math.Abs(expected[i] - actual[i]) > ChannelTolerance) differing++;
                await Assert.That((long)differing * 10_000).IsLessThanOrEqualTo((long)expected.Length * OutlierBasisPoints);
                await Assert.That(expected.Count(value => value > 40)).IsGreaterThan(expected.Length / 8);
            }
        }
    }
}
