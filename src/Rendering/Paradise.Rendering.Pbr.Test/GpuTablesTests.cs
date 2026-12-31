using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class GpuTablesTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FixtureUniforms
    {
        public GpuTableOffsetsGpu Tables;
        public uint Meshes;
        public uint Levels;
        public uint LevelGroups;
        public uint Groups;
    }

    private static BufferHandle Output<T>(IReadbackRenderer backend, int count) where T : unmanaged =>
        backend.CreateBuffer(new BufferDesc("TablesFixture", (ulong)Math.Max(1, count) * (ulong)Unsafe.SizeOf<T>(),
            BufferUsage.Storage | BufferUsage.CopySrc));

    private static T[] Read<T>(IReadbackRenderer backend, BufferHandle buffer, int count) where T : unmanaged =>
        MemoryMarshal.Cast<byte, T>(backend.ReadbackBuffer(buffer, 0, (ulong)Math.Max(1, count) * (ulong)Unsafe.SizeOf<T>()))
            [..count].ToArray();

    [Test]
    public async Task packed_tables_decode_on_the_gpu_to_the_records_the_cpu_wrote()
    {
        const uint Size = 64;
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return;
        }
        using (backend)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var scene = GpuDrivenTests.Scene(pbr).Scene;
            scene.Visibility.GpuDriven = true;
            GpuDrivenTests.Render(backend, pbr, scene);
            var store = pbr.Pipeline.Find<GpuDrivenFeature>()!.Scene;

            var program = ShaderProgramLoader.Load(typeof(GpuTablesTests).Assembly, "Shaders.gpuTablesFixture");
            var mesh = default(GpuMeshGpu);
            ShaderMirror.Storage(program, "meshes", ref mesh)
                .Field("firstLevel", ref mesh.FirstLevel)
                .Field("levelCount", ref mesh.LevelCount)
                .Field("flags", ref mesh.Flags)
                .Padding("padding0")
                .Field("boundsMin", ref mesh.BoundsMin)
                .Field("boundsMax", ref mesh.BoundsMax)
                .Field("lodSphere", ref mesh.LodSphere)
                .End();
            var level = default(GpuLevelGpu);
            ShaderMirror.Storage(program, "levels", ref level)
                .Field("firstGroup", ref level.FirstGroup)
                .Field("mirroredFirstGroup", ref level.MirroredFirstGroup)
                .Field("groupCount", ref level.GroupCount)
                .Field("threshold", ref level.Threshold)
                .End();
            var group = default(GpuGroupGpu);
            ShaderMirror.Storage(program, "groups", ref group)
                .Field("indexCount", ref group.IndexCount)
                .Field("firstIndex", ref group.FirstIndex)
                .Field("baseVertex", ref group.BaseVertex)
                .Field("visibleOffset", ref group.VisibleOffset)
                .End();

            var expectedMeshes = store.MeshRecords.ToArray();
            var expectedLevels = store.LevelRecords.ToArray();
            var expectedLevelGroups = store.LevelGroupRecords.ToArray();
            var expectedGroups = store.GroupRecords.ToArray();
            await Assert.That(expectedLevels.Length).IsGreaterThan(3);
            await Assert.That(expectedGroups.Length).IsGreaterThan(3);
            var uniforms = new FixtureUniforms
            {
                Tables = store.Tables.Offsets,
                Meshes = (uint)expectedMeshes.Length,
                Levels = (uint)expectedLevels.Length,
                LevelGroups = (uint)expectedLevelGroups.Length,
                Groups = (uint)expectedGroups.Length,
            };
            var uniformBuffer = backend.CreateBufferWithData<FixtureUniforms>(new BufferDesc("TablesFixture", 0, BufferUsage.Uniform), [uniforms]);
            var meshes = Output<GpuMeshGpu>(backend, expectedMeshes.Length);
            var levels = Output<GpuLevelGpu>(backend, expectedLevels.Length);
            var levelGroups = Output<uint>(backend, expectedLevelGroups.Length);
            var groups = Output<GpuGroupGpu>(backend, expectedGroups.Length);
            var pipeline = backend.CreateComputePipeline(program, "decode");
            var bindings = backend.CreateBindGroup(new BindGroupDesc("TablesFixture", ShaderPrograms.FindGroup(program, 0),
            new[]
            {
                BindGroupEntryDesc.ForBuffer(0, uniformBuffer, 0, (ulong)Unsafe.SizeOf<FixtureUniforms>()),
                BindGroupEntryDesc.ForBuffer(1, store.Tables.Buffer, 0, store.Tables.Bytes),
                BindGroupEntryDesc.ForBuffer(2, meshes, 0, (ulong)Math.Max(1, expectedMeshes.Length) * (ulong)Unsafe.SizeOf<GpuMeshGpu>()),
                BindGroupEntryDesc.ForBuffer(3, levels, 0, (ulong)expectedLevels.Length * (ulong)Unsafe.SizeOf<GpuLevelGpu>()),
                BindGroupEntryDesc.ForBuffer(4, levelGroups, 0, (ulong)expectedLevelGroups.Length * sizeof(uint)),
                BindGroupEntryDesc.ForBuffer(5, groups, 0, (ulong)expectedGroups.Length * (ulong)Unsafe.SizeOf<GpuGroupGpu>()),
            }));
            var writer = new ArrayBufferWriter<RenderCommand>();
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginComputePass();
            encoder.SetComputePipeline(pipeline);
            encoder.SetBindGroup(0, bindings);
            encoder.Dispatch(new DispatchCommand((uint)(Math.Max(expectedLevelGroups.Length, expectedGroups.Length) + 63) / 64, 1, 1));
            encoder.EndComputePass();
            backend.SubmitOffscreen(new RenderCommandStream(writer.WrittenMemory, default));

            await Assert.That(Read<GpuMeshGpu>(backend, meshes, expectedMeshes.Length)).IsEquivalentTo(expectedMeshes);
            await Assert.That(Read<GpuLevelGpu>(backend, levels, expectedLevels.Length)).IsEquivalentTo(expectedLevels);
            await Assert.That(Read<uint>(backend, levelGroups, expectedLevelGroups.Length)).IsEquivalentTo(expectedLevelGroups);
            await Assert.That(Read<GpuGroupGpu>(backend, groups, expectedGroups.Length)).IsEquivalentTo(expectedGroups);

            backend.DestroyBindGroup(bindings);
            backend.DestroyComputePipeline(pipeline);
            foreach (var buffer in new[] { uniformBuffer, meshes, levels, levelGroups, groups }) backend.DestroyBuffer(buffer);
        }
    }
}
