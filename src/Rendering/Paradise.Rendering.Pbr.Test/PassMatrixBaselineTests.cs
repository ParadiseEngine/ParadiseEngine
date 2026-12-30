using System.Globalization;
using System.Numerics;
using System.Text;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The 24 combinations of shadow type, SSAO, scene-color capture and bloom are held
/// against both the submitted command stream and the rendered image.</summary>
/// <remarks>Directional lights contribute four cascade viewports and point lights six cube-face
/// viewports inside one atlas pass. Signatures are adapter-independent; pixel baselines are
/// keyed by runtime identifier. Refresh intentional renderer changes with
/// <c>PARADISE_UPDATE_GOLDEN=1</c>, then inspect the source diff and captures.</remarks>
public class PassMatrixBaselineTests
{
    private const uint Size = 128; // → bloom chain of 4 levels (64,32,16,8), i.e. 7 bloom passes

    /// <summary>Per-channel difference treated as equal. Baselines are keyed by RID, not by GPU, and two
    /// GPUs sharing a RID (the CI Mac and a developer's) round a few 8-bit samples differently. Any real
    /// regression moves samples by more than one step.</summary>
    private const int ChannelTolerance = 1;

    /// <summary>Samples per 10 000 allowed past <see cref="ChannelTolerance"/> (0.25%: 163 of a 128×128
    /// frame's 65 536). SSAO's noise sampled at shadow edges lands a few dozen pixels on a different
    /// side of the edge on another GPU of the same RID (the CI Mac drifted 81 samples, max 18), while a
    /// regression moves whole regions: a shifted cascade or a lost light reaches thousands.</summary>
    private const int OutlierBasisPoints = 25;

    private static IReadbackRenderer? TryCreateHeadlessOrSkip()
    {
        try
        {
            // Dawn's default capabilities on either backend, so the stream matches the committed signatures.
            return TestBackend.CreateHeadlessBaseline(Size, Size);
        }
        catch (AdapterUnavailableException ex)
        {
            GpuRequirement.Skip($"No WebGPU adapter available on this host: {ex.Message}");
            return null;
        }
        catch (DllNotFoundException ex)
        {
            GpuRequirement.Skip($"WebGPU native library not loadable on this host: {ex.Message}");
            return null;
        }
    }

    private enum Shadows { None, Directional, Point }

    private readonly record struct Case(Shadows Shadows, bool Ssao, bool Capture, bool Bloom)
    {
        internal string Name =>
            $"shadows-{Shadows.ToString().ToLowerInvariant()}" +
            $"_ssao-{On(Ssao)}_capture-{On(Capture)}_bloom-{On(Bloom)}";

        private static string On(bool b) => b ? "on" : "off";
    }

    private static IEnumerable<Case> Matrix()
    {
        foreach (var shadows in new[] { Shadows.None, Shadows.Directional, Shadows.Point })
            foreach (var ssao in new[] { false, true })
                foreach (var capture in new[] { false, true })
                    foreach (var bloom in new[] { false, true })
                        yield return new Case(shadows, ssao, capture, bloom);
    }

    [Test]
    public async Task pass_matrix_matches_the_committed_baseline()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;

        var structureDrift = new StringBuilder();
        var pixelDrift = new StringBuilder();
        var cullingDrift = new StringBuilder();
        var cases = 0;

        try
        {
            foreach (var testCase in Matrix())
            {
                cases++;
                var recorder = new RecordingRenderer(backend) { HideMergedDraws = true };

                // A renderer per case, not one reused across the matrix. Several of its resources
                // are persistent (the atlas allocations, the draw ring), so a shared instance would
                // make each case's structure depend on which cases ran before it — and a golden
                // that only holds in matrix order is worse than none.
                var switches = new FeatureSwitches();
                using var pbr = new PbrRenderer(recorder, switches, Size, Size);
                switches.Set(PbrFeatures.SceneColorCapture.Id, testCase.Capture);

                var scene = BuildScene(pbr, testCase);

                // Warm up lazy pipeline variants so the baseline holds the steady frame.
                for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
                recorder.Clear();
                pbr.RenderFrame(scene);

                CheckSignature(testCase, recorder, structureDrift);
                CheckPixels(testCase, backend, pixelDrift);
                CheckCulling(testCase, pbr, cullingDrift);
            }
        }
        finally
        {
            backend.Dispose();
        }

        await Assert.That(cases).IsEqualTo(24);

        var report = new StringBuilder();
        if (structureDrift.Length > 0)
            report.Append("Pass structure drifted:\n").Append(structureDrift);
        if (pixelDrift.Length > 0)
            report.Append("Pixels drifted:\n").Append(pixelDrift);
        if (cullingDrift.Length > 0)
            report.Append("Culling did not remove what it should:\n").Append(cullingDrift);
        if (report.Length > 0)
            report.Append("\nInspect the actual output under ").Append(GoldenStore.FailureDirectory)
                  .Append(", or re-baseline with PARADISE_UPDATE_GOLDEN=1.\n");

        await Assert.That(report.ToString()).IsEmpty();
    }

    /// <summary>The native Vulkan backend renders every case within the tolerances the RID baselines allow, against
    /// Dawn on the same machine (on its Vulkan backend where it has one, so both share the driver).</summary>
    /// <remarks>Pixel baselines exist only for the RIDs a maintainer committed, so this is how the Vulkan backend is
    /// held to them everywhere: it must agree with the backend those baselines were taken from.</remarks>
    [Test]
    public async Task vulkan_renders_the_pass_matrix_as_dawn_does()
    {
        IReadbackRenderer vulkan;
        try
        {
            vulkan = GpuRequirement.Accept(Paradise.Rendering.Vulkan.VulkanRenderer.CreateHeadless(
                new Paradise.Rendering.Vulkan.VulkanRendererOptions { DisabledFeatures = TestBackend.WebGpuEquivalent }, Size, Size));
        }
        catch (Exception error) when (error is Paradise.Rendering.Vulkan.VulkanUnavailableException or DllNotFoundException)
        {
            Skip.Test($"No Vulkan 1.3 device: {error.Message}");
            return;
        }

        using (vulkan)
        {
            var dawn = TryCreateDawn(WebGpuBackend.Vulkan) ?? TryCreateDawn(WebGpuBackend.Default);
            if (dawn is null)
            {
                GpuRequirement.Skip("No WebGPU adapter to compare against.");
                return;
            }

            var drift = new StringBuilder();
            using (dawn)
            {
                foreach (var testCase in Matrix())
                {
                    var expected = RenderCase(dawn, testCase);
                    var actual = RenderCase(vulkan, testCase);
                    Compare(testCase.Name, expected, actual, drift);
                }
            }
            await Assert.That(drift.ToString()).IsEmpty();
        }
    }

    /// <summary>Every case drawn with its materials on a surface shader that changes nothing (#555) is the stock
    /// frame, byte for byte.</summary>
    [Test]
    public async Task a_surface_shader_that_changes_nothing_renders_every_case_as_the_stock_material_does()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        var drift = new StringBuilder();
        try
        {
            var surface = PbrSurfaceShader.Load(typeof(PassMatrixBaselineTests).Assembly, "Shaders.plainSurface");
            foreach (var testCase in Matrix())
            {
                var expected = RenderCase(backend, testCase);
                var actual = RenderCase(backend, testCase, surface);
                if (!actual.AsSpan().SequenceEqual(expected)) drift.Append("  ").Append(testCase.Name).Append('\n');
            }
        }
        finally
        {
            backend.Dispose();
        }
        await Assert.That(drift.ToString()).IsEmpty();
    }

    /// <summary>Where the backend merges indirect draws and so has geometry pooled, every case is byte for byte the frame
    /// drawn from buffers of the primitives' own.</summary>
    [Test]
    public async Task pooled_geometry_renders_every_case_as_geometry_in_its_own_buffers_does()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        var drift = new StringBuilder();
        using (backend)
        {
            if (!backend.MergesIndirectDraws)
            {
                Skip.Test("The backend does not merge indirect draws, so without multi-draw it pools no geometry.");
                return;
            }
            foreach (var testCase in Matrix())
            {
                var expected = RenderCase(new RecordingRenderer(backend) { HideMergedDraws = true }, backend, testCase);
                var actual = RenderCase(backend, testCase);
                if (!actual.AsSpan().SequenceEqual(expected)) drift.Append("  ").Append(testCase.Name).Append('\n');
            }
        }
        await Assert.That(drift.ToString()).IsEmpty();
    }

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

    private static byte[] RenderCase(IReadbackRenderer backend, Case testCase, PbrSurfaceShader? surface = null) =>
        RenderCase(backend, backend, testCase, surface);

    private static byte[] RenderCase(IRenderer renderer, IReadbackRenderer backend, Case testCase, PbrSurfaceShader? surface = null)
    {
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(renderer, switches, Size, Size);
        switches.Set(PbrFeatures.SceneColorCapture.Id, testCase.Capture);
        var scene = BuildScene(pbr, testCase, surface is null ? 0 : pbr.RegisterSurfaceShader(surface));
        for (var i = 0; i < 4; i++) pbr.RenderFrame(scene);
        return backend.ReadbackColor(out _, out _).ToArray();
    }

    private static void Compare(string name, byte[] expected, byte[] actual, StringBuilder drift)
    {
        var differing = 0;
        var worst = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            var delta = Math.Abs(expected[i] - actual[i]);
            if (delta <= ChannelTolerance) continue;
            differing++;
            worst = Math.Max(worst, delta);
        }
        if ((long)differing * 10_000 <= (long)expected.Length * OutlierBasisPoints) return;
        GoldenStore.WriteFailureArtifact(name + "-vulkan", "bgra", actual);
        GoldenStore.WriteFailureArtifact(name + "-dawn", "bgra", expected);
        drift.Append("  ").Append(name).Append(CultureInfo.InvariantCulture,
            $": {differing} of {expected.Length} channel samples differ by more than {ChannelTolerance} (max delta {worst}).\n");
    }

    /// <summary>Checks graph culling for scene-disabled bloom and SSAO while their engine features remain enabled.</summary>
    /// <remarks>At 128×128 the bloom chain has seven passes and the prepass has one.</remarks>
    private static void CheckCulling(Case testCase, PbrRenderer pbr, StringBuilder drift)
    {
        var expected = (testCase.Bloom ? 0 : 7) + (testCase.Ssao ? 0 : 1);
        var actual = pbr.CulledPassCountForTest;
        if (actual != expected)
        {
            drift.Append("  ").Append(testCase.Name)
                 .Append(CultureInfo.InvariantCulture, $": culled {actual} passes, expected {expected}.\n");
        }
    }

    private static void CheckSignature(Case testCase, RecordingRenderer recorder, StringBuilder drift)
    {
        var actual = FrameSignature.Format(testCase.Name, recorder.LastPresentedFrame).ReplaceLineEndings("\n");

        if (GoldenStore.UpdateMode)
        {
            GoldenStore.WriteSignature(testCase.Name, actual);
            return;
        }

        var expected = GoldenStore.ReadSignature(testCase.Name);
        if (expected is null)
        {
            drift.Append("  ").Append(testCase.Name).Append(": no committed signature.\n");
            GoldenStore.WriteFailureArtifact(testCase.Name, "txt", Encoding.UTF8.GetBytes(actual));
            return;
        }
        if (expected == actual) return;

        GoldenStore.WriteFailureArtifact(testCase.Name, "txt", Encoding.UTF8.GetBytes(actual));
        drift.Append("  ").Append(testCase.Name).Append(":\n")
             .Append(FirstDifference(expected, actual));
    }

    private static void CheckPixels(Case testCase, IReadbackRenderer backend, StringBuilder drift)
    {
        var pixels = backend.ReadbackColor(out var width, out var height);
        var capture = new ColorReadback(pixels, width, height);

        using var encoded = new MemoryStream();
        PngWriter.Write(encoded, in capture, backend.ColorFormat);
        var png = encoded.ToArray();

        if (GoldenStore.UpdateMode)
        {
            GoldenStore.WritePixels(testCase.Name, png);
            return;
        }

        if (!GoldenStore.HasPixelBaseline) return; // no baseline for this RID; signature still guards

        var goldenPng = GoldenStore.ReadPixels(testCase.Name);
        if (goldenPng is null)
        {
            drift.Append("  ").Append(testCase.Name).Append(": no committed image for this adapter.\n");
            GoldenStore.WriteFailureArtifact(testCase.Name, "png", png);
            return;
        }

        var (expected, ew, eh) = PngReader.ReadRgba(goldenPng);
        var (actual, aw, ah) = PngReader.ReadRgba(png);

        if (ew != aw || eh != ah)
        {
            drift.Append("  ").Append(testCase.Name)
                 .Append(CultureInfo.InvariantCulture, $": size {aw}x{ah}, expected {ew}x{eh}.\n");
            GoldenStore.WriteFailureArtifact(testCase.Name, "png", png);
            return;
        }

        var differing = 0;
        var worst = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            var delta = Math.Abs(expected[i] - actual[i]);
            if (delta <= ChannelTolerance) continue;
            differing++;
            if (delta > worst) worst = delta;
        }
        if (differing == 0) return;
        if ((long)differing * 10_000 <= (long)expected.Length * OutlierBasisPoints) return;

        GoldenStore.WriteFailureArtifact(testCase.Name, "png", png);
        drift.Append("  ").Append(testCase.Name)
             .Append(CultureInfo.InvariantCulture,
                 $": {differing} of {expected.Length} channel samples differ by more than {ChannelTolerance} (max delta {worst}; {OutlierBasisPoints / 100.0:0.##}% may).\n");
    }

    /// <summary>The first differing line, with a little context. A whole-file diff in an assertion
    /// message is unreadable; the pass name and the line are what identify the regression.</summary>
    private static string FirstDifference(string expected, string actual)
    {
        var e = expected.Split('\n');
        var a = actual.Split('\n');
        for (var i = 0; i < Math.Max(e.Length, a.Length); i++)
        {
            var el = i < e.Length ? e[i] : "<end of file>";
            var al = i < a.Length ? a[i] : "<end of file>";
            if (el == al) continue;
            return $"    line {i + 1}\n      expected: {el}\n      actual:   {al}\n";
        }
        return "    (files differ only in trailing whitespace)\n";
    }

    /// <summary>One scene, exercising every bucket the pass table branches on: a sky background, an
    /// opaque bucket (so the SSAO pre-pass and the shadow casters have work), and a blend bucket (so
    /// the capture split has a second half to render). Bright emissive-ish albedo under a strong
    /// light keeps some pixels above the bloom threshold, so the bloom chain has something to
    /// gather — a black bloom mip would make the case pass for the wrong reason.</summary>
    /// <param name="programId">The program every material draws with: the stock one, or a surface shader's.</param>
    private static PbrScene BuildScene(PbrRenderer pbr, Case testCase, int programId = 0)
    {
        var (vertices, indices) = Procedural.UnitCube();

        int Material(PbrMaterialDesc desc) => pbr.Materials.AddMaterial(in desc, default, programId);
        var groundId = Material(new PbrMaterialDesc { Name = "default", BaseColorFactor = new Vector4(0.45f, 0.46f, 0.5f, 1f), RoughnessFactor = 0.8f });
        var cubeId = Material(new PbrMaterialDesc
        {
            Name = "default", BaseColorFactor = new Vector4(0.85f, 0.62f, 0.18f, 1f), MetallicFactor = 0.1f, RoughnessFactor = 0.35f,
        });
        var glassId = Material(BlendMaterial());

        var ground = new PbrMesh([pbr.UploadPrimitive(vertices, indices, groundId)]);
        var cube = new PbrMesh([pbr.UploadPrimitive(vertices, indices, cubeId)]);
        var glass = new PbrMesh([pbr.UploadPrimitive(vertices, indices, glassId)]);

        var eye = new Vector3(2.2f, 1.8f, 3.2f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = eye,
            },
            HasSkyBackground = true,
            SkyTopColor = new Vector3(0.10f, 0.22f, 0.52f),
            SkyHorizonColor = new Vector3(0.52f, 0.60f, 0.72f),
            SkyGroundBottom = new Vector3(0.04f, 0.04f, 0.05f),
            SkyGroundHorizon = new Vector3(0.18f, 0.17f, 0.16f),
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Filmic, Exposure = 1.1f, White = 4f },
            Bloom = new PbrBloom { Enabled = testCase.Bloom, Threshold = 0.9f, Knee = 0.4f, Intensity = 0.7f },
            Ssao = new PbrSsao { Enabled = testCase.Ssao, Radius = 0.6f, Intensity = 2f },
        };

        scene.Lights.Add(testCase.Shadows switch
        {
            Shadows.Point => new PbrLight
            {
                Type = PbrLightType.Point,
                Position = new Vector3(1.6f, 2.4f, 1.6f),
                Color = new Vector3(1f, 0.92f, 0.78f),
                Intensity = 14f,
                Range = 12f,
                CastsShadows = true,
            },
            Shadows.Directional => new PbrLight
            {
                Type = PbrLightType.Directional,
                Direction = Vector3.Normalize(new Vector3(0.45f, 1f, 0.55f)),
                Intensity = 3.2f,
                CastsShadows = true,
            },
            _ => new PbrLight
            {
                Type = PbrLightType.Directional,
                Direction = Vector3.Normalize(new Vector3(0.45f, 1f, 0.55f)),
                Intensity = 3.2f,
            },
        });

        scene.Instances.Add(new PbrInstance
        {
            Mesh = ground,
            Model = Matrix4x4.CreateScale(new Vector3(6f, 0.12f, 6f)) * Matrix4x4.CreateTranslation(0f, -0.7f, 0f),
        });
        scene.Instances.Add(new PbrInstance { Mesh = cube });
        scene.Instances.Add(new PbrInstance
        {
            Mesh = glass,
            Model = Matrix4x4.CreateScale(new Vector3(1.4f, 1.4f, 0.06f)) * Matrix4x4.CreateTranslation(-0.15f, 0.35f, 1.15f),
        });
        return scene;
    }

    private static PbrMaterialDesc BlendMaterial() => new PbrMaterialDesc
    {
        Name = "baseline-blend",
        BaseColorFactor = new Vector4(0.55f, 0.78f, 0.95f, 0.45f),
        RoughnessFactor = 0.2f,
        AlphaMode = PbrAlphaMode.Blend,
    };
}
