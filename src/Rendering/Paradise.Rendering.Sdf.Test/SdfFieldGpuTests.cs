using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>Common/sdfShapes.slang, the include a game's compute shader samples the field with,
/// against <see cref="SdfField"/> on the CPU.</summary>
/// <remarks>Not in parallel, like <see cref="SdfRendererGpuTests"/>.</remarks>
[NotInParallel]
public class SdfFieldGpuTests
{
    private const float NormalEpsilon = 1e-3f;

    [StructLayout(LayoutKind.Sequential)]
    private struct FieldQuery
    {
        public Vector4 Counts;
    }

    /// <summary>Points on a grid through the parity scene, and each projected onto the surface,
    /// where normals and blended materials matter.</summary>
    private static Vector4[] QueryPoints(SdfField field)
    {
        var points = new List<Vector4>();
        for (var z = 0; z < 8; z++)
        for (var y = 0; y < 6; y++)
        for (var x = 0; x < 10; x++)
        {
            var p = new Vector3(-2.4f + 0.53f * x, -0.3f + 0.47f * y, -1.1f + 0.49f * z);
            points.Add(new Vector4(p, 1f));
            var distance = field.Distance(p);
            if (MathF.Abs(distance) > 1.5f) continue;
            points.Add(new Vector4(p - field.Normal(p) * distance, 1f));
        }
        return points.ToArray();
    }

    /// <summary>Whether a point's CPU normal is steady across nearby taps, so float rounding
    /// between pipelines cannot excuse a GPU normal that disagrees.</summary>
    private static bool SteadyNormal(SdfField field, Vector3 p) =>
        Vector3.Dot(field.Normal(p, NormalEpsilon), field.Normal(p, 2f * NormalEpsilon)) > 0.9999f
        && Vector3.Dot(field.Normal(p, NormalEpsilon), field.Normal(p + new Vector3(2e-3f), NormalEpsilon)) > 0.9999f;

    [Test]
    public async Task the_shapes_include_folds_the_field_as_sdf_field_does()
    {
        using var backend = TestFrame.Backend(4);
        if (backend is null) return;
        var scene = TestFrame.ParityScene();
        var field = new SdfField();
        field.Set(CollectionsMarshal.AsSpan(scene.Shapes));
        var points = QueryPoints(field);

        var program = ShaderProgramLoader.Load(typeof(SdfFieldGpuTests).Assembly, "Shaders.fieldQueryFixture");
        SdfUniformLayout.ValidateShapes(program);
        var pipeline = backend.CreateComputePipeline(program);
        var query = new FieldQuery { Counts = new Vector4(field.Count, points.Length, NormalEpsilon, 0f) };
        var queryBuffer = backend.CreateBufferWithData(new BufferDesc("Test.FieldQuery", 16, BufferUsage.Uniform),
            MemoryMarshal.CreateReadOnlySpan(ref query, 1));
        var shapesSize = (ulong)(field.Count * Unsafe.SizeOf<SdfShapeGpu>());
        var shapes = backend.CreateBufferWithData(new BufferDesc("Test.FieldShapes", shapesSize, BufferUsage.Storage), field.Shapes);
        var pointsSize = (ulong)(points.Length * 16);
        var pointBuffer = backend.CreateBufferWithData<Vector4>(new BufferDesc("Test.FieldPoints", pointsSize, BufferUsage.Storage), points);
        var resultsSize = pointsSize * 3;
        var results = backend.CreateBuffer(new BufferDesc("Test.FieldResults", resultsSize, BufferUsage.Storage | BufferUsage.CopySrc));
        var group = backend.CreateBindGroup(new BindGroupDesc("Test.FieldQuery", program.Layout.Groups[0],
        new[]
        {
            BindGroupEntryDesc.ForBuffer(0, queryBuffer, 0, 16),
            BindGroupEntryDesc.ForBuffer(1, pointBuffer, 0, pointsSize),
            BindGroupEntryDesc.ForBuffer(2, shapes, 0, shapesSize),
            BindGroupEntryDesc.ForBuffer(3, results, 0, resultsSize),
        }));

        var commands = new ArrayBufferWriter<RenderCommand>(8);
        var encoder = new RenderCommandEncoder(commands);
        encoder.BeginComputePass();
        encoder.SetComputePipeline(pipeline);
        encoder.SetBindGroup(0, group);
        encoder.Dispatch(new DispatchCommand((uint)(points.Length + 63) / 64, 1, 1));
        encoder.EndComputePass();
        backend.SubmitOffscreen(new RenderCommandStream(commands.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty));
        var gpu = MemoryMarshal.Cast<byte, Vector4>(backend.ReadbackBuffer(results, 0, resultsSize)).ToArray();

        backend.DestroyBindGroup(group);
        backend.DestroyBuffer(results);
        backend.DestroyBuffer(pointBuffer);
        backend.DestroyBuffer(shapes);
        backend.DestroyBuffer(queryBuffer);
        backend.DestroyComputePipeline(pipeline);

        var worstDistance = 0f;
        var worstFold = 0f;
        var worstMaterial = 0f;
        var worstNormal = 0f;
        var normalsJudged = 0;
        for (var i = 0; i < points.Length; i++)
        {
            var p = new Vector3(points[i].X, points[i].Y, points[i].Z);
            var cpuDistance = field.Sample(p, out var material);
            var normalAndFold = gpu[i * 3];
            var albedo = gpu[i * 3 + 1];
            var emission = gpu[i * 3 + 2];

            worstFold = MathF.Max(worstFold, MathF.Abs(normalAndFold.X));
            worstDistance = MathF.Max(worstDistance, MathF.Abs(emission.W - cpuDistance));
            worstMaterial = MathF.Max(worstMaterial, MathF.Max(
                (new Vector3(albedo.X, albedo.Y, albedo.Z) - material.Albedo).Length() + MathF.Abs(albedo.W - material.Roughness),
                (new Vector3(emission.X, emission.Y, emission.Z) - material.Emissive).Length()));
            if (!SteadyNormal(field, p)) continue;
            normalsJudged++;
            var normal = new Vector3(normalAndFold.Y, normalAndFold.Z, normalAndFold.W);
            worstNormal = MathF.Max(worstNormal, 1f - Vector3.Dot(normal, field.Normal(p, NormalEpsilon)));
        }

        await Assert.That(points.Length).IsGreaterThan(600);
        await Assert.That(normalsJudged).IsGreaterThan(points.Length / 2);
        await Assert.That(worstFold).IsLessThan(1e-6f);
        await Assert.That(worstDistance).IsLessThan(1e-4f);
        await Assert.That(worstMaterial).IsLessThan(1e-3f);
        await Assert.That(worstNormal).IsLessThan(1e-3f);
    }

    [Test]
    public async Task a_program_reading_the_shapes_include_matches_the_packed_layout()
    {
        var program = ShaderProgramLoader.Load(typeof(SdfFieldGpuTests).Assembly, "Shaders.fieldQueryFixture");
        SdfUniformLayout.ValidateShapes(program);
        var binding = program.Layout.Groups[0].Entries.Single(entry => entry.Binding == 2);
        await Assert.That(binding.Type).IsEqualTo(BindingResourceType.ReadonlyStorageBuffer);
    }
}
