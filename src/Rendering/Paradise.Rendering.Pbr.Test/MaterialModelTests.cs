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
        public float NdotL, NdotV, NdotH, Roughness;
        public Vector3 SpecularColor;
        public float Specular, Ior, Clearcoat, Pad0, Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModelResult
    {
        public Vector3 F0;
        public float CoatWeight, Lobe, Furnace, Pad0, Pad1;
    }

    private static ModelPoint[] Points()
    {
        float[] cosines = [0.05f, 0.3f, 0.7f, 1f];
        float[] roughnesses = [0.04f, 0.1f, 0.3f, 0.6f, 1f];
        (float Ior, float Specular, Vector3 Color)[] dielectrics =
        [
            (1.5f, 1f, Vector3.One), (1f, 1f, Vector3.One), (0f, 1f, Vector3.One), (1.33f, 0.5f, new Vector3(1f, 0.5f, 0f)),
            (2.4f, 1f, new Vector3(3f, 8f, 0.2f)), (1.5f, 0f, Vector3.One),
        ];
        var points = new List<ModelPoint>();
        foreach (var ndl in cosines)
            foreach (var ndv in cosines)
                foreach (var ndh in new[] { 0.2f, 0.9f, 0.999f, 1f })
                    foreach (var roughness in roughnesses)
                    {
                        var (ior, specular, color) = dielectrics[points.Count % dielectrics.Length];
                        points.Add(new ModelPoint
                        {
                            NdotL = ndl, NdotV = ndv, NdotH = ndh, Roughness = roughness,
                            Ior = ior, Specular = specular, SpecularColor = color, Clearcoat = points.Count % 5 / 4f,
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

    [Test]
    public async Task each_term_is_the_formula_evaluated_in_csharp()
    {
        var points = Points();
        if (Evaluate(points) is not { } results) return;
        var wrong = new List<string>();
        for (var i = 0; i < points.Length; i++)
        {
            var (p, r) = (points[i], results[i]);
            var f0 = MaterialModels.DielectricF0(p.Ior, p.Specular, p.SpecularColor);
            if (!Near(f0.X, r.F0.X, Tolerance) || !Near(f0.Y, r.F0.Y, Tolerance) || !Near(f0.Z, r.F0.Z, Tolerance))
                wrong.Add($"F0 at IOR {p.Ior}, specular {p.Specular} {p.SpecularColor}: {r.F0}, expected {f0}");
            var weight = MaterialModels.ClearcoatWeight(p.Clearcoat, p.NdotV);
            if (!Near(weight, r.CoatWeight, Tolerance)) wrong.Add($"coat weight at {p.NdotV}: {r.CoatWeight}, expected {weight}");
            var lobe = MaterialModels.GgxLobe(p.NdotL, p.NdotV, p.NdotH, p.Roughness);
            if (!Near(lobe, r.Lobe, LobeTolerance))
                wrong.Add($"lobe at {p.NdotL}, {p.NdotV}, {p.NdotH}, roughness {p.Roughness}: {r.Lobe}, expected {lobe}");
        }
        await Assert.That(wrong).IsEmpty();
        // The default dielectric is the constant the base programs use.
        await Assert.That(MaterialModels.DielectricF0(1.5f, 1f, Vector3.One).X).IsEqualTo(0.04f).Within(1e-7f);
    }

    /// <summary>The coat's lobe integrated over a uniform white hemisphere: with no Fresnel term it may return at most all
    /// of it, so that its weight, which the layers under it lose, bounds what the coat adds.</summary>
    [Test]
    public async Task the_coats_lobe_returns_no_more_than_it_receives()
    {
        var points = Points().DistinctBy(static p => (p.NdotV, p.Roughness)).ToArray();
        if (Evaluate(points) is not { } results) return;
        var furnace = points.Zip(results, static (p, r) => (p.NdotV, p.Roughness, r.Furnace)).ToArray();
        await Assert.That(furnace.Where(static f => !(f.Furnace <= 1f + 1e-3f))).IsEmpty();
        await Assert.That(furnace.Where(static f => !(f.Furnace > 0f))).IsEmpty();
        // It is the reflection it stands for: at an ordinary roughness and facing the surface, nearly all of it.
        await Assert.That(furnace.Where(static f => f is { NdotV: 1f, Roughness: 0.3f }).Single().Furnace).IsGreaterThan(0.95f);
    }
}
