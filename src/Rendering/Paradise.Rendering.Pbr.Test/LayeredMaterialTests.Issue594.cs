using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Paradise.Testing;

namespace Paradise.Rendering.Pbr.Test;

// SCRATCH (#594): diagnostics that report through a failure on Metal. Not for merge.
public partial class LayeredMaterialTests
{
    [Test]
    public async Task issue594_probe()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            var adapter = TestBackend.Describe(backend);
            var log = new StringBuilder();
            log.AppendLine(CultureInfo.InvariantCulture, $"{adapter}; {RuntimeInformation.OSDescription}; {DateTime.UtcNow:O}");

            Vector4[] Draw(PbrAlphaMode mode = PbrAlphaMode.Opaque, string? entry = null, bool specularAa = true, bool priming = true,
                bool spheres = true, bool doubleSided = true, int rings = 24, int segments = 48, int frames = 2, bool coverage = false,
                bool light = true)
            {
                using var rig = new Rig(backend, null);
                if (!specularAa) rig.Pbr.Pipeline.Find<SceneFeature>()!.SetSpecularAa(0f, 0f);
                var program = entry is null
                    ? 0
                    : rig.Pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.issue594Fixture"),
                        new MaterialProgramOptions { OpaqueCoverage = coverage }, fragmentEntryPoint: entry);
                var desc = s_plain with { AlphaMode = mode, DoubleSided = doubleSided };
                var material = rig.Pbr.Materials.AddMaterial(in desc, default, program);
                var (vertices, indices) = Sphere(rings, segments);
                var mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, material)]);
                var scene = Studio(rig, material);
                scene.Instances.Clear();
                if (!light) scene.Lights.Clear();
                if (spheres)
                    for (var i = 0; i < 3; i++)
                        scene.Instances.Add(new PbrInstance
                        {
                            Mesh = mesh, JointOffset = -1,
                            Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(i * 0.7f - 0.7f, 0f, 0f),
                        });
                scene.Instancing.Enabled = false;
                scene.Visibility.DepthPrimingEnabled = priming;
                var image = rig.Render(scene, frames);
                var errors = rig.Errors();
                if (errors.Length > 0) log.AppendLine("ERRORS: " + errors);
                return image;
            }

            var sky = Draw(spheres: false);
            bool Background(Vector4[] image, int x, int y) =>
                x < 0 || y < 0 || x >= Size || y >= Size || image[y * (int)Size + x] == sky[y * (int)Size + x];

            void Compare(string name, Func<Vector4[]> first, Func<Vector4[]> second, Vector4[]? coverage = null)
            {
                Vector4[] a, b;
                try
                {
                    (a, b) = (first(), second());
                }
                catch (Exception error)
                {
                    log.AppendLine(CultureInfo.InvariantCulture, $"== {name}: {error.GetType().Name}: {error.Message}");
                    return;
                }
                coverage ??= a;
                var n = Differing(a, b, 0f);
                var outline = 0;
                var lines = new List<string>();
                for (var i = 0; i < a.Length; i++)
                {
                    if (a[i] == b[i]) continue;
                    var (x, y) = (i % (int)Size, i / (int)Size);
                    var edge = Background(coverage, x - 1, y) || Background(coverage, x + 1, y) || Background(coverage, x, y - 1) || Background(coverage, x, y + 1);
                    var corner = Background(coverage, x - 1, y - 1) || Background(coverage, x + 1, y - 1) || Background(coverage, x - 1, y + 1) || Background(coverage, x + 1, y + 1);
                    if (edge || corner) outline++;
                    if (lines.Count < 6)
                        lines.Add(string.Create(CultureInfo.InvariantCulture,
                            $"  ({x},{y}) q({x & 1},{y & 1}) edge={(edge ? 1 : 0)} corner={(corner ? 1 : 0)} d={Distance(a[i], b[i]):E2} a={a[i].X:G6},{a[i].Y:G6},{a[i].Z:G6} b={b[i].X:G6},{b[i].Y:G6},{b[i].Z:G6}"));
                }
                log.AppendLine(CultureInfo.InvariantCulture, $"== {name}: {n} differ, {outline} of them on an outline");
                foreach (var line in lines) log.AppendLine(line);
            }

            var opaque = Draw();
            var masked = Draw(PbrAlphaMode.Mask);
            Compare("stock opaque, twice", () => opaque, () => Draw());
            Compare("stock masked, twice", () => masked, () => Draw(PbrAlphaMode.Mask));
            Compare("stock opaque vs masked", () => opaque, () => masked);
            Compare("stock opaque vs masked, specular AA off", () => Draw(specularAa: false), () => Draw(PbrAlphaMode.Mask, specularAa: false));
            Compare("stock opaque vs masked, 48x96 sphere", () => Draw(rings: 48, segments: 96), () => Draw(PbrAlphaMode.Mask, rings: 48, segments: 96));
            Compare("fixture plain vs discard last", () => Draw(entry: "fragmentPlain"), () => Draw(entry: "fragmentDiscardLast"));
            Compare("fixture plain vs plain with a sample mask", () => Draw(entry: "fragmentPlain"), () => Draw(entry: "fragmentPlainCoverage"));
            Compare("fixture discard last vs plain with a sample mask", () => Draw(entry: "fragmentDiscardLast"), () => Draw(entry: "fragmentPlainCoverage"));
            Compare("fragmentDdx vs fragmentDdxDiscard", () => Draw(entry: "fragmentDdx"), () => Draw(entry: "fragmentDdxDiscard"), opaque);
            Compare("fragmentDdx vs fragmentDdxCoverage", () => Draw(entry: "fragmentDdx"), () => Draw(entry: "fragmentDdxCoverage"), opaque);
            Compare("fragmentDdxDiscard vs fragmentDdxCoverage", () => Draw(entry: "fragmentDdxDiscard"), () => Draw(entry: "fragmentDdxCoverage"), opaque);

            // Both texels of a quad's row share one horizontal derivative where it is the difference of the two.
            foreach (var probe in new[] { "fragmentDdx", "fragmentDdxDiscard", "fragmentDdxCoverage" })
            {
                try
                {
                    var image = Draw(entry: probe);
                    var (pairs, shared) = (0, 0);
                    for (var y = 0; y < Size; y++)
                        for (var x = 0; x + 1 < Size; x += 2)
                        {
                            if (Background(opaque, x, y) || Background(opaque, x + 1, y)) continue;
                            pairs++;
                            if (image[y * (int)Size + x] == image[y * (int)Size + x + 1]) shared++;
                        }
                    log.AppendLine(CultureInfo.InvariantCulture, $"== {probe}: {shared} of {pairs} quad rows on the spheres hold one derivative");
                }
                catch (Exception error)
                {
                    log.AppendLine(CultureInfo.InvariantCulture, $"== {probe}: {error.GetType().Name}: {error.Message}");
                }
            }

            if (log.Length > 0) throw new InvalidOperationException(log.ToString());
            await Assert.That(log.Length).IsEqualTo(0);
        }
    }
}
