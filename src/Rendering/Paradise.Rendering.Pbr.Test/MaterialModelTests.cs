using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Each term of <c>Common/materialModels.slang</c> on the GPU against the same formula in C# (#579).</summary>
public class MaterialModelTests
{
    /// <summary>The relative error allowed a term. A smooth lobe's peak is the difference of numbers near 1 in single
    /// precision, so the lobe has <see cref="LobeTolerance"/>.</summary>
    private const float Tolerance = 1e-4f;
    private const float LobeTolerance = 5e-3f;

    [StructLayout(LayoutKind.Sequential)]
    private struct ModelPoint
    {
        public Vector3 L;
        public float Roughness;
        public Vector3 V;
        public float Anisotropy;
        public Vector3 H;
        public float SheenRoughness;
        public Vector3 SpecularColor;
        public float Specular, Ior, Clearcoat, FilmIor, FilmThickness;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModelResult
    {
        public Vector3 F0;
        public float CoatWeight, Lobe, Furnace, AnisotropicLobe, SheenLobe;
        public Vector3 Iridescent;
        public float SheenAlbedo;
        public Vector3 BentNormal;
        public float Pad;
    }

    private static Vector3 Direction(float cosine, float degrees)
    {
        var (sin, cos) = MathF.SinCos(degrees * MathF.PI / 180f);
        var radius = MathF.Sqrt(1f - cosine * cosine);
        return new Vector3(radius * cos, radius * sin, cosine);
    }

    /// <summary>Directions and roughnesses in full; the other parameters cycle through theirs, at lengths that share no factor.</summary>
    private static ModelPoint[] Points()
    {
        float[] cosines = [0.05f, 0.3f, 0.7f, 1f];
        float[] roughnesses = [0.04f, 0.1f, 0.3f, 0.6f, 1f];
        float[] anisotropies = [0f, 0.3f, 0.7f, 1f];
        float[] sheens = [0.07f, 0.1f, 0.2f, 0.35f, 0.5f, 0.75f, 1f];
        (float Ior, float Thickness)[] films = [(1.3f, 400f), (1.3f, 100f), (1.8f, 550f), (1.0f, 300f), (2.4f, 0f), (1.3f, 1200f), (1.1f, 0.01f), (1.6f, 250f), (0.8f, 300f)];
        (float Ior, float Specular, Vector3 Color)[] dielectrics =
        [
            (1.5f, 1f, Vector3.One), (1f, 1f, Vector3.One), (0f, 1f, Vector3.One), (1.33f, 0.5f, new Vector3(1f, 0.5f, 0f)),
            (2.4f, 1f, new Vector3(3f, 8f, 0.2f)), (1.5f, 0f, Vector3.One),
        ];
        var points = new List<ModelPoint>();
        foreach (var ndl in cosines)
            foreach (var ndv in cosines)
                foreach (var (ndh, turn) in new[] { (0.2f, 0f), (0.9f, 90f), (0.999f, 35f), (1f, 0f), (0f, 0f) })
                    foreach (var roughness in roughnesses)
                    {
                        var i = points.Count;
                        var (ior, specular, color) = dielectrics[i % dielectrics.Length];
                        var (l, v) = (Direction(ndl, 40f + 65f * (i % 5)), Direction(ndv, 200f + 35f * (i % 3)));
                        points.Add(new ModelPoint
                        {
                            // 0 stands for the half vector of L and V itself.
                            L = l, V = v, H = ndh == 0f ? Vector3.Normalize(l + v) : Direction(ndh, turn), Roughness = roughness,
                            Ior = ior, Specular = specular, SpecularColor = color, Clearcoat = i % 5 / 4f,
                            Anisotropy = anisotropies[i % anisotropies.Length], SheenRoughness = sheens[i % sheens.Length],
                            FilmIor = films[i % films.Length].Ior, FilmThickness = films[i % films.Length].Thickness,
                        });
                    }
        return [.. points];
    }

    private static ModelResult[]? Evaluate(ModelPoint[] points)
    {
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(16, 16); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
        using (backend)
        {
            var program = ShaderProgramLoader.Load(typeof(MaterialModelTests).Assembly, "Shaders.materialModelFixture");
            var input = backend.CreateBufferWithData<ModelPoint>(new BufferDesc("ModelPoints", 0, BufferUsage.Storage), points);
            var bytes = (ulong)points.Length * (ulong)Unsafe.SizeOf<ModelResult>();
            var output = backend.CreateBuffer(new BufferDesc("ModelResults", bytes, BufferUsage.Storage | BufferUsage.CopySrc));
            var pipeline = backend.CreateComputePipeline(program);
            var bindings = backend.CreateBindGroup(new BindGroupDesc("MaterialModels", ShaderPrograms.FindGroup(program, 0), new[]
            {
                BindGroupEntryDesc.ForBuffer(0, input, 0, (ulong)points.Length * (ulong)Unsafe.SizeOf<ModelPoint>()),
                BindGroupEntryDesc.ForBuffer(1, output, 0, bytes),
            }));
            var writer = new ArrayBufferWriter<RenderCommand>();
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginComputePass();
            encoder.SetComputePipeline(pipeline);
            encoder.SetBindGroup(0, bindings);
            encoder.Dispatch(new DispatchCommand((uint)points.Length, 1, 1));
            encoder.EndComputePass();
            backend.SubmitOffscreen(new RenderCommandStream(writer.WrittenMemory, default));
            var results = MemoryMarshal.Cast<byte, ModelResult>(backend.ReadbackBuffer(output, 0, bytes)).ToArray();
            backend.DestroyBindGroup(bindings);
            backend.DestroyComputePipeline(pipeline);
            backend.DestroyBuffer(input);
            backend.DestroyBuffer(output);
            return results;
        }
    }

    private static bool Near(float expected, float actual, float tolerance) =>
        MathF.Abs(actual - expected) <= tolerance * MathF.Max(MathF.Abs(expected), 1e-2f);

    private static bool Near(Vector3 expected, Vector3 actual, float tolerance) =>
        Near(expected.X, actual.X, tolerance) && Near(expected.Y, actual.Y, tolerance) && Near(expected.Z, actual.Z, tolerance);

    [Test]
    public async Task each_term_is_the_formula_evaluated_in_csharp()
    {
        var points = Points();
        if (Evaluate(points) is not { } results) return;
        var wrong = new List<string>();
        void Check(bool near, string term, ModelPoint p, object actual, object expected)
        {
            if (!near) wrong.Add($"{term}: {actual}, expected {expected}, at L {p.L} V {p.V} H {p.H} roughness {p.Roughness} " +
                $"anisotropy {p.Anisotropy} sheen {p.SheenRoughness} film {p.FilmIor} {p.FilmThickness}");
        }
        for (var i = 0; i < points.Length; i++)
        {
            var (p, r) = (points[i], results[i]);
            var f0 = MaterialModels.DielectricF0(p.Ior, p.Specular, p.SpecularColor);
            Check(Near(f0, r.F0, Tolerance), "F0", p, r.F0, f0);
            var weight = MaterialModels.ClearcoatWeight(p.Clearcoat, p.V.Z);
            Check(Near(weight, r.CoatWeight, Tolerance), "coat weight", p, r.CoatWeight, weight);
            var lobe = MaterialModels.GgxLobe(p.L.Z, p.V.Z, p.H.Z, p.Roughness);
            Check(Near(lobe, r.Lobe, LobeTolerance), "lobe", p, r.Lobe, lobe);
            var anisotropic = MaterialModels.GgxAnisotropicLobe(p.L, p.V, p.H, p.Roughness, p.Anisotropy);
            Check(Near(anisotropic, r.AnisotropicLobe, LobeTolerance), "anisotropic lobe", p, r.AnisotropicLobe, anisotropic);
            var bent = MaterialModels.AnisotropicBentNormal(Vector3.UnitZ, Vector3.UnitY, p.V, p.Roughness, p.Anisotropy);
            Check(Vector3.Distance(bent, r.BentNormal) <= 1e-3f, "bent normal", p, r.BentNormal, bent);
            var sheen = MaterialModels.SheenLobe(p.L.Z, p.V.Z, p.H.Z, p.SheenRoughness);
            Check(Near(sheen, r.SheenLobe, LobeTolerance), "sheen lobe", p, r.SheenLobe, sheen);
            var albedo = MaterialModels.SheenAlbedo(p.V.Z, p.SheenRoughness);
            Check(Near(albedo, r.SheenAlbedo, LobeTolerance), "sheen albedo", p, r.SheenAlbedo, albedo);
            // Its interference terms cancel, so the film's tolerance is absolute.
            var film = MaterialModels.IridescentFresnel(p.V.Z, p.FilmIor, p.FilmThickness, f0);
            Check(Vector3.Distance(film, r.Iridescent) <= 2e-3f, "iridescent Fresnel", p, r.Iridescent, film);
        }
        await Assert.That(wrong).IsEmpty();
        // The default dielectric is the constant the base programs use.
        await Assert.That(MaterialModels.DielectricF0(1.5f, 1f, Vector3.One).X).IsEqualTo(0.04f).Within(1e-7f);
    }

    /// <summary>The fit the shader scales by, against the lobe it stands for integrated over the hemisphere, at angles and
    /// roughnesses it was not all fitted at.</summary>
    [Test]
    public async Task the_sheens_albedo_is_its_lobe_integrated()
    {
        var wrong = new List<string>();
        foreach (var roughness in new[] { 0.07f, 0.12f, 0.18f, 0.25f, 0.33f, 0.47f, 0.61f, 0.78f, 0.9f, 1f })
            foreach (var cosine in new[] { 0.015f, 0.06f, 0.13f, 0.22f, 0.4f, 0.65f, 0.85f, 1f })
            {
                var integral = MathF.Min(MaterialModels.SheenAlbedoIntegral(cosine, roughness), 1f);
                var fit = MaterialModels.SheenAlbedo(cosine, roughness);
                if (!(MathF.Abs(fit - integral) <= 0.035f)) wrong.Add($"at {cosine}, roughness {roughness}: {fit}, integrated {integral}");
            }
        await Assert.That(wrong).IsEmpty();
    }

    /// <summary>The anisotropic lobe over a uniform hemisphere returns at most what it receives; so does a white sheen over a
    /// white diffuse base that its albedo scales, to within the fit, from a sheen roughness of 0.25 up. Below it the lobe
    /// itself returns more than 1 near grazing, as KHR_materials_sheen defines it.</summary>
    [Test]
    public async Task the_new_lobes_return_no_more_than_they_receive()
    {
        var most = 0f;
        foreach (var roughness in new[] { 0.1f, 0.3f, 0.6f, 1f })
            foreach (var strength in new[] { 0f, 0.5f, 1f })
                foreach (var v in new[] { Direction(0.1f, 0f), Direction(0.1f, 90f), Direction(0.5f, 45f), Vector3.UnitZ })
                    most = MathF.Max(most, AnisotropicFurnace(v, roughness, strength));
        await Assert.That(most).IsLessThanOrEqualTo(1.005f);
        await Assert.That(AnisotropicFurnace(Vector3.UnitZ, 0.3f, 0.5f)).IsGreaterThan(0.85f);

        foreach (var roughness in new[] { 0.25f, 0.5f, 1f })
            foreach (var ndv in new[] { 0.05f, 0.2f, 0.5f, 1f })
            {
                var under = 0f;
                const int steps = 200;
                for (var i = 0; i < steps; i++)
                {
                    var ndl = (i + 0.5f) / steps;
                    under += MathF.Min(1f - MaterialModels.SheenAlbedo(ndv, roughness), 1f - MaterialModels.SheenAlbedo(ndl, roughness)) * 2f * ndl / steps;
                }
                await Assert.That(under + MaterialModels.SheenAlbedoIntegral(ndv, roughness)).IsLessThanOrEqualTo(1.035f)
                    .Because($"at {ndv}, roughness {roughness}");
            }
    }

    /// <summary>The integral of D * V * NdotL, over half vectors drawn from the anisotropic distribution.</summary>
    private static float AnisotropicFurnace(Vector3 v, float roughness, float anisotropy)
    {
        const int steps = 160;
        var ab = roughness * roughness;
        var at = float.Lerp(ab, 1f, anisotropy * anisotropy);
        var sum = 0f;
        for (var i = 0; i < steps; i++)
            for (var j = 0; j < steps; j++)
            {
                var u = (i + 0.5f) / steps;
                var slope = MathF.Sqrt(u / (1f - u));
                var (sin, cos) = MathF.SinCos(MathF.Tau * (j + 0.5f) / steps);
                var h = Vector3.Normalize(new Vector3(at * slope * cos, ab * slope * sin, 1f));
                var vdh = Vector3.Dot(v, h);
                var l = 2f * vdh * h - v;
                if (vdh <= 0f || l.Z <= 0f) continue;
                var d = h.X * h.X / (at * at) + h.Y * h.Y / (ab * ab) + h.Z * h.Z;
                sum += MaterialModels.GgxAnisotropicLobe(l, v, h, roughness, anisotropy) * (at * ab * d * d) * l.Z * 4f * vdh / h.Z;
            }
        return sum / (steps * steps);
    }

    /// <summary>The coat's lobe integrated over a uniform white hemisphere: with no Fresnel term it may return at most all
    /// of it, so that its weight, which the layers under it lose, bounds what the coat adds.</summary>
    [Test]
    public async Task the_coats_lobe_returns_no_more_than_it_receives()
    {
        var points = Points().DistinctBy(static p => (p.V.Z, p.Roughness)).ToArray();
        if (Evaluate(points) is not { } results) return;
        var furnace = points.Zip(results, static (p, r) => (NdotV: p.V.Z, p.Roughness, r.Furnace)).ToArray();
        await Assert.That(furnace.Where(static f => !(f.Furnace <= 1f + 1e-3f))).IsEmpty();
        await Assert.That(furnace.Where(static f => !(f.Furnace > 0f))).IsEmpty();
        // It is the reflection it stands for: at an ordinary roughness and facing the surface, nearly all of it.
        await Assert.That(furnace.Where(static f => f is { NdotV: 1f, Roughness: 0.3f }).Single().Furnace).IsGreaterThan(0.95f);
    }
}
