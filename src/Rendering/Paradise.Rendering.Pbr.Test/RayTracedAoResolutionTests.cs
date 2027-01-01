using System.Globalization;
using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Ray-traced ambient occlusion traced below the prepass's size starts its rays on the surface the prepass holds.</summary>
/// <remarks>Both parities of each side are drawn: where a reduced texel's centre falls in the prepass pixel it reads depends on
/// them, and at an odd size on the side of the screen too.</remarks>
public class RayTracedAoResolutionTests
{
    private const int Cell = 16;

    private static readonly float[] s_scales = [0.5f, 0.7f, 1f];

    private static IReadbackRenderer? Backend(uint width, uint height)
    {
        try { return TestBackend.CreateHeadless(width, height); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    private sealed record Occlusion(Vector4[] Texels, int Width, int Height)
    {
        public int Occluded => Texels.Count(static texel => texel.X < 1f);

        /// <summary>The mean over the texels whose centres lie in each square of Cell output pixels.</summary>
        public double[] Cells(uint width, uint height)
        {
            var columns = (int)(width / Cell);
            var rows = (int)(height / Cell);
            var sums = new double[columns * rows];
            var counts = new int[columns * rows];
            for (var y = 0; y < Height; y++)
                for (var x = 0; x < Width; x++)
                {
                    var column = (int)((x + 0.5) / Width * width / Cell);
                    var row = (int)((y + 0.5) / Height * height / Cell);
                    if (column >= columns || row >= rows) continue;
                    sums[row * columns + column] += Texels[y * Width + x].X;
                    counts[row * columns + column]++;
                }
            for (var i = 0; i < sums.Length; i++) sums[i] /= counts[i];
            return sums;
        }
    }

    private static Occlusion Trace(IReadbackRenderer backend, uint width, uint height, bool rayQueries, float scale, int rays, Func<PbrRenderer, PbrScene> build)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), width, height);
        pbr.TraceForTest.HardwareEnabled = rayQueries;
        var scene = build(pbr);
        scene.RayTracedAo = new PbrRayTracedAo { Enabled = true, RaysPerPixel = rays, ResolutionScale = scale };
        var tracedWidth = (uint)MathF.Ceiling(width * scale);
        var tracedHeight = (uint)MathF.Ceiling(height * scale);
        var capture = new TextureCapture(backend, PbrResults.RayTracedAo, tracedWidth, tracedHeight);
        pbr.Pipeline.Add(capture);
        pbr.BuildTraceGeometry();
        pbr.RenderFrame(scene);
        if (pbr.TraceForTest.HasHardwareScene != rayQueries) throw new InvalidOperationException("The frame took the other tracer.");
        return new Occlusion(capture.Read(), (int)tracedWidth, (int)tracedHeight);
    }

    private static bool[] Tracers(IReadbackRenderer backend) => backend.SupportsRayQuery ? [false, true] : [false];

    /// <summary>A floor seen at a grazing angle, level or falling to one side, with nothing on it.</summary>
    private static PbrScene Slope(PbrRenderer pbr, float roll)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var eye = new Vector3(0f, 1.6f, 6f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0f, 0.6f, 0f), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, pbr.AspectRatio, 0.1f, 100f),
                Position = eye,
            },
        };
        scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One))]),
            Model = Matrix4x4.CreateScale(40f, 0.1f, 40f) * Matrix4x4.CreateTranslation(0f, -0.05f, 0f) * Matrix4x4.CreateRotationZ(roll),
        });
        return scene;
    }

    [Test]
    [Arguments(640u, 360u)]
    [Arguments(639u, 359u)]
    [Arguments(640u, 359u)]
    [Arguments(639u, 360u)]
    public async Task a_slope_with_nothing_on_it_is_open_at_every_size(uint width, uint height)
    {
        using var backend = Backend(width, height);
        if (backend is null) return;
        var occluded = new List<string>();
        foreach (var rayQueries in Tracers(backend))
            foreach (var roll in new[] { 0f, 0.35f })
                foreach (var scale in s_scales)
                {
                    var texels = Trace(backend, width, height, rayQueries, scale, rays: 4, pbr => Slope(pbr, roll)).Occluded;
                    if (texels > 0) occluded.Add(string.Create(CultureInfo.InvariantCulture, $"{texels} texels at scale {scale}, roll {roll}, ray queries {rayQueries}"));
                }
        await Assert.That(string.Join("; ", occluded)).IsEmpty();
    }

    [Test]
    [Arguments(640u, 360u)]
    [Arguments(639u, 359u)]
    public async Task a_reduced_trace_finds_what_a_full_one_finds(uint width, uint height)
    {
        using var backend = Backend(width, height);
        if (backend is null) return;
        foreach (var rayQueries in Tracers(backend))
        {
            double[] Cells(float scale) =>
                Trace(backend, width, height, rayQueries, scale, rays: 64, static pbr => new RenderScaleScene(pbr, ScaleEffects.RayTracedAo).Scene).Cells(width, height);
            var full = Cells(1f);
            await Assert.That(full.Min()).IsLessThan(0.6);
            foreach (var scale in new[] { 0.5f, 0.7f })
            {
                var apart = full.Zip(Cells(scale), static (a, b) => Math.Abs(a - b)).ToArray();
                TestContext.Current?.Output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"RTAO {width}x{height} scale {scale} ray queries {rayQueries}: cells differ by {apart.Average():0.0000} on average and {apart.Max():0.000} at worst"));
                await Assert.That(apart.Average()).IsLessThan(0.005);
                await Assert.That(apart.Max()).IsLessThan(0.1);
            }
        }
    }
}
