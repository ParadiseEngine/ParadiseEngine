using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>The temporal resolve (#474): neutral without jitter, converging on coverage a single
/// ray per pixel misses, and carrying its history only across frames the GPU ran.</summary>
[NotInParallel]
public class SdfTemporalGpuTests
{
    private const uint Size = 96;
    private const int Center = (int)Size / 2;

    // An orthographic camera 6 units across, so a unit is 16 pixels.
    private static SdfScene DarkScene()
    {
        var scene = TestFrame.LinearScene(TestFrame.Orthographic(new Vector3(0f, 0f, 5f), Vector3.Zero, 6f));
        scene.Sky = new SdfSky { Zenith = Vector3.Zero, Horizon = Vector3.Zero, Ground = Vector3.Zero, AmbientIntensity = 0f };
        return scene;
    }

    /// <summary>A glowing ring of radius 2 (32 pixels) facing the camera, its tube a fraction of a
    /// pixel thick.</summary>
    private static SdfShape ThinTorus(float tube) =>
        SdfShape.Torus(Matrix4x4.CreateRotationX(MathF.PI / 2f), 2f, tube) with
        {
            Material = new SdfMaterial(Vector3.Zero, 1f, 0f, Vector3.One),
        };

    /// <summary>How much of the ring shows at each of <paramref name="count"/> angles: the
    /// brightness summed across it, half a pixel at a time from 3 pixels inside to 3 outside, so
    /// about one pixel's worth per pixel crossed. Its coverage, wherever it falls among pixels.</summary>
    private static double[] RingProfile(byte[] pixels, int count)
    {
        var sums = new double[count];
        for (var i = 0; i < count; i++)
        {
            var angle = 2.0 * Math.PI * i / count;
            var sum = 0.0;
            for (var radius = 29.0; radius <= 35.0; radius += 0.5)
            {
                var x = (int)Math.Round(Center + radius * Math.Cos(angle));
                var y = (int)Math.Round(Center - radius * Math.Sin(angle));
                sum += TestFrame.Pixel(pixels, Size, x, y).R;
            }
            sums[i] = sum / 2.0;
        }
        return sums;
    }

    /// <summary>How unevenly the ring shows: the spread of its profile over its mean.</summary>
    private static double Unevenness(double[] profile)
    {
        var mean = profile.Average();
        return Math.Sqrt(profile.Select(value => (value - mean) * (value - mean)).Average()) / mean;
    }

    private sealed class FailingFeature : IRenderFeature
    {
        public bool Fail;
        public FeatureDefinition Definition { get; } = new("test.sdfFailingTemporalFrame", true, "Fails the frame on request.");
        public FrameRequirements Requires => FrameRequirements.None;

        public void Resize(uint width, uint height)
        {
        }

        public void Setup(in FrameContext frame)
        {
            if (Fail) throw new InvalidOperationException("The frame fails after the jitter was chosen.");
        }

        public void Dispose()
        {
        }
    }

    [Test]
    public async Task without_jitter_the_resolve_keeps_the_frame_it_is_given()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var plain = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        using var temporal = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.ParityScene();
        var expected = TestFrame.Render(backend, plain, scene).ToArray();

        scene.Temporal = new SdfTemporal { Enabled = true, JitterScale = 0f };
        byte[] resolved = [];
        for (var i = 0; i < 6; i++) resolved = TestFrame.Render(backend, temporal, scene).ToArray();

        await Assert.That(temporal.LastPassNames.Contains("Sdf.Temporal")).IsTrue();
        await Assert.That(temporal.Pipeline.Find<SdfTemporalFeature>()!.HistoryReady).IsTrue();
        // Every frame is the same picture, so blending them changes nothing but rounding.
        var largest = 0;
        for (var i = 0; i < expected.Length; i++) largest = Math.Max(largest, Math.Abs(expected[i] - resolved[i]));
        await Assert.That(largest).IsLessThanOrEqualTo(1);
    }

    [Test]
    public async Task jittered_frames_converge_on_a_ring_thinner_than_a_pixel()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var plain = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        using var temporal = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // A tube about 0.8 of a pixel across, the hit threshold included.
        var scene = DarkScene();
        scene.Shapes.Add(ThinTorus(0.02f));

        // One ray per pixel finds the ring only where a pixel's centre falls on it: measured, 26
        // of 120 directions show nothing.
        var aliased = RingProfile(TestFrame.Render(backend, plain, scene), 120);
        await Assert.That(aliased.Count(sum => sum < 8)).IsGreaterThan(15);

        // Jittered and accumulated, the ring shows all the way round and evenly: its coverage
        // rather than a choice between all and nothing (measured: none missing, unevenness 0.22
        // against 0.61).
        scene.Temporal = new SdfTemporal { Enabled = true };
        byte[] resolved = [];
        for (var i = 0; i < 4 * SdfTemporalFeature.SampleCount; i++) resolved = TestFrame.Render(backend, temporal, scene).ToArray();
        var settled = RingProfile(resolved, 120);
        await Assert.That(settled.Count(sum => sum < 8)).IsEqualTo(0);
        await Assert.That(Unevenness(settled)).IsLessThan(Unevenness(aliased) * 0.5);
        // The rest of the frame stays dark.
        await Assert.That(TestFrame.Pixel(resolved, Size, Center, Center)).IsEqualTo((0, 0, 0));
    }

    /// <summary>A failed frame leaves the jitter sample, the history and the previous camera as
    /// the last submitted frame left them (#451).</summary>
    [Test]
    public async Task a_failed_frame_leaves_the_history_as_the_last_submitted_frame_left_it()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var steady = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        using var failing = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var failure = new FailingFeature();
        failing.Pipeline.Add(failure, SdfFeatureOrder.Temporal + 1);
        var scene = DarkScene();
        scene.Shapes.Add(ThinTorus(0.02f));
        scene.Temporal = new SdfTemporal { Enabled = true };
        for (var i = 0; i < 3; i++)
        {
            TestFrame.Render(backend, steady, scene);
            TestFrame.Render(backend, failing, scene);
        }

        failure.Fail = true;
        var threw = false;
        try
        {
            failing.RenderFrame(scene);
        }
        catch (Exception)
        {
            threw = true;
        }
        failure.Fail = false;
        await Assert.That(threw).IsTrue();

        for (var i = 0; i < 3; i++)
        {
            var expected = TestFrame.Render(backend, steady, scene);
            var actual = TestFrame.Render(backend, failing, scene);
            await Assert.That(actual.AsSpan().SequenceEqual(expected)).IsTrue();
        }
    }
}
