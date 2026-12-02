using System.Buffers;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>Rasterization follows WebGPU's conventions: clip-space +Y is up, counter-clockwise is front, and
/// instance and vertex indices include the draw's first instance and base vertex.</summary>
public class RasterGpuTests
{
    private static readonly float[] s_counterClockwise = [-1f, -1f, 0.5f, 3f, -1f, 0.5f, -1f, 3f, 0.5f];
    private static readonly float[] s_clockwise = [-1f, -1f, 0.5f, -1f, 3f, 0.5f, 3f, -1f, 0.5f];

    private static bool Draws(VulkanRenderer renderer, CullMode cull, float[] triangle, FrontFace frontFace = FrontFace.CounterClockwise)
    {
        var program = VulkanTest.Load("cull");
        var pipeline = renderer.CreatePipeline(program, renderer.ColorFormat, cullMode: cull, frontFace: frontFace);
        var vb = renderer.CreateBufferWithData(new BufferDesc("cull-vb", 0, BufferUsage.Vertex), (ReadOnlySpan<float>)triangle);
        try
        {
            var writer = new ArrayBufferWriter<RenderCommand>(8);
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginPass(0);
            encoder.SetPipeline(pipeline);
            encoder.SetVertexBuffer(0, vb, 0, (ulong)(triangle.Length * sizeof(float)));
            encoder.Draw(new DrawCommand(3, 1, 0, 0));
            encoder.EndPass();
            renderer.Submit(new RenderCommandStream(writer.WrittenMemory, VulkanTest.BackbufferPass(ColorRgba.Black)));
            var pixels = renderer.ReadbackColor(out _, out _);
            long sum = 0;
            for (var i = 0; i < pixels.Length; i += 4) sum += pixels[i] + pixels[i + 1] + pixels[i + 2];
            return sum / (pixels.Length / 4 * 3.0) > 10.0;
        }
        finally
        {
            renderer.DestroyPipeline(pipeline);
            renderer.DestroyBuffer(vb);
        }
    }

    [Test]
    public async Task back_face_culling_drops_clockwise_triangles_only()
    {
        using var renderer = VulkanTest.CreateOrSkip(64, 64);
        if (renderer is null) return;

        await Assert.That(Draws(renderer, CullMode.None, s_counterClockwise)).IsTrue();
        await Assert.That(Draws(renderer, CullMode.None, s_clockwise)).IsTrue();
        await Assert.That(Draws(renderer, CullMode.Back, s_counterClockwise)).IsTrue();
        await Assert.That(Draws(renderer, CullMode.Back, s_clockwise)).IsFalse();
        await Assert.That(Draws(renderer, CullMode.Front, s_counterClockwise)).IsFalse();
        await Assert.That(Draws(renderer, CullMode.Front, s_clockwise)).IsTrue();
        await Assert.That(Draws(renderer, CullMode.Back, s_clockwise, FrontFace.Clockwise)).IsTrue();
        await Assert.That(Draws(renderer, CullMode.Back, s_counterClockwise, FrontFace.Clockwise)).IsFalse();
    }

    [Test]
    public async Task clip_space_y_points_up_and_readback_is_top_down()
    {
        using var renderer = VulkanTest.CreateOrSkip(32, 32);
        if (renderer is null) return;

        // A triangle covering only the upper half of clip space (y > 0).
        float[] upper = [-1f, 0f, 0.5f, 3f, 0f, 0.5f, -1f, 3f, 0.5f];
        await Assert.That(Draws(renderer, CullMode.None, upper)).IsTrue();
        var pixels = renderer.ReadbackColor(out var width, out _);
        await Assert.That(VulkanTest.Pixel(pixels, width, 4, 2).R).IsEqualTo((byte)255);
        await Assert.That(VulkanTest.Pixel(pixels, width, 4, 29).R).IsEqualTo((byte)0);
    }

    [Test]
    public async Task viewports_map_the_upper_left_of_the_target_like_webgpu()
    {
        using var renderer = VulkanTest.CreateOrSkip(32, 32);
        if (renderer is null) return;

        var program = VulkanTest.Load("cull");
        var pipeline = renderer.CreatePipeline(program, renderer.ColorFormat);
        float[] full = [-1f, -1f, 0.5f, 3f, -1f, 0.5f, -1f, 3f, 0.5f];
        var vb = renderer.CreateBufferWithData(new BufferDesc("vb", 0, BufferUsage.Vertex), (ReadOnlySpan<float>)full);
        var writer = new ArrayBufferWriter<RenderCommand>(8);
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginPass(0);
        encoder.SetPipeline(pipeline);
        encoder.SetViewport(0, 0, 16, 16);
        encoder.SetVertexBuffer(0, vb, 0, 36);
        encoder.Draw(new DrawCommand(3, 1, 0, 0));
        encoder.SetViewport(0, 0, 32, 32);
        encoder.SetScissorRect(24, 24, 8, 8);
        encoder.Draw(new DrawCommand(3, 1, 0, 0));
        encoder.EndPass();
        renderer.Submit(new RenderCommandStream(writer.WrittenMemory, VulkanTest.BackbufferPass(ColorRgba.Black)));
        var pixels = renderer.ReadbackColor(out var width, out _);

        await Assert.That(VulkanTest.Pixel(pixels, width, 2, 2).R).IsEqualTo((byte)255);
        await Assert.That(VulkanTest.Pixel(pixels, width, 14, 14).R).IsEqualTo((byte)255);
        await Assert.That(VulkanTest.Pixel(pixels, width, 20, 2).R).IsEqualTo((byte)0);
        await Assert.That(VulkanTest.Pixel(pixels, width, 2, 20).R).IsEqualTo((byte)0);
        await Assert.That(VulkanTest.Pixel(pixels, width, 28, 28).R).IsEqualTo((byte)255);
        await Assert.That(VulkanTest.Pixel(pixels, width, 20, 28).R).IsEqualTo((byte)0);
    }

    private delegate void Recorder(ref RenderCommandEncoder encoder);

    private sealed class Columns : IDisposable
    {
        private readonly VulkanRenderer _renderer;

        public Columns(VulkanRenderer renderer)
        {
            _renderer = renderer;
            Program = VulkanTest.Load("instancedColumns");
            Pipeline = renderer.CreatePipeline(Program, renderer.ColorFormat);
            float[] quad = [0f, 0f, 1f, 0f, 0f, 1f, 1f, 1f];
            Vertices = renderer.CreateBufferWithData(new BufferDesc("quad", 0, BufferUsage.Vertex), (ReadOnlySpan<float>)quad);
            ushort[] indices = [0, 1, 2, 2, 1, 3];
            Indices = renderer.CreateBufferWithData(new BufferDesc("quad-indices", 0, BufferUsage.Index), (ReadOnlySpan<ushort>)indices);
            float[] colors = [1, 0, 0, 1, 0, 1, 0, 1, 0, 0, 1, 1, 1, 1, 1, 1];
            ColorBuffer = renderer.CreateBufferWithData(new BufferDesc("colors", 0, BufferUsage.Storage), (ReadOnlySpan<float>)colors);
            Group = renderer.CreateBindGroup(new BindGroupDesc("columns", VulkanTest.Group(Program, 0),
                new[] { BindGroupEntryDesc.ForBuffer(0, ColorBuffer, 0, 64) }));
        }

        public ShaderProgramDesc Program { get; }
        public PipelineHandle Pipeline { get; }
        public BufferHandle Vertices { get; }
        public BufferHandle Indices { get; }
        public BufferHandle ColorBuffer { get; }
        public BindGroupHandle Group { get; }

        public byte[] Render(Recorder draw)
        {
            var writer = new ArrayBufferWriter<RenderCommand>(16);
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginPass(0);
            encoder.SetPipeline(Pipeline);
            encoder.SetBindGroup(0, Group);
            encoder.SetVertexBuffer(0, Vertices, 0, 32);
            encoder.SetIndexBuffer(Indices, IndexFormat.Uint16, 0, 12);
            draw(ref encoder);
            encoder.EndPass();
            _renderer.Submit(new RenderCommandStream(writer.WrittenMemory, VulkanTest.BackbufferPass(ColorRgba.Black)));
            return _renderer.ReadbackColor(out _, out _);
        }

        public void Dispose()
        {
            _renderer.DestroyBindGroup(Group);
            _renderer.DestroyBuffer(ColorBuffer);
            _renderer.DestroyBuffer(Indices);
            _renderer.DestroyBuffer(Vertices);
            _renderer.DestroyPipeline(Pipeline);
        }
    }

    private static async Task AssertColumns(byte[] pixels, params bool[] drawn)
    {
        (byte, byte, byte)[] expected = [(255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 255)];
        for (var column = 0u; column < 4; column++)
        {
            var actual = VulkanTest.Pixel(pixels, 32, column * 8 + 4, 16);
            await Assert.That(actual).IsEqualTo(drawn[column] ? expected[column] : ((byte)0, (byte)0, (byte)0));
        }
    }

    [Test]
    public async Task instance_index_includes_the_first_instance()
    {
        using var renderer = VulkanTest.CreateOrSkip(32, 32);
        if (renderer is null) return;
        using var columns = new Columns(renderer);

        var pixels = columns.Render((ref RenderCommandEncoder e) => e.DrawIndexed(new DrawIndexedCommand(6, 2, 0, 0, 2)));
        await AssertColumns(pixels, false, false, true, true).ConfigureAwait(false);
        pixels = columns.Render((ref RenderCommandEncoder e) => e.Draw(new DrawCommand(3, 1, 0, 1)));
        await Assert.That(VulkanTest.Pixel(pixels, 32, 9, 30)).IsEqualTo(((byte)0, (byte)255, (byte)0));
    }

    [Test]
    public async Task indirect_draws_honour_a_gpu_written_first_instance_and_count()
    {
        using var renderer = VulkanTest.CreateOrSkip(32, 32);
        if (renderer is null) return;
        await Assert.That(renderer.SupportsIndirectFirstInstance).IsTrue();
        using var columns = new Columns(renderer);
        // Three records: instance 1, instances 2..3, then instance 0.
        uint[] records = [6, 1, 0, 0, 1, 6, 2, 0, 0, 2, 6, 1, 0, 0, 0];
        var arguments = renderer.CreateBufferWithData(new BufferDesc("args", 0, BufferUsage.Indirect | BufferUsage.Storage), (ReadOnlySpan<uint>)records);
        uint[] count = [2];
        var counts = renderer.CreateBufferWithData(new BufferDesc("count", 0, BufferUsage.Indirect | BufferUsage.Storage), (ReadOnlySpan<uint>)count);
        try
        {
            var pixels = columns.Render((ref RenderCommandEncoder e) => e.DrawIndexedIndirect(new DrawIndexedIndirectCommand(arguments, 20)));
            await AssertColumns(pixels, false, false, true, true).ConfigureAwait(false);

            if (renderer.SupportsMultiDrawIndirect)
            {
                pixels = columns.Render((ref RenderCommandEncoder e) => e.MultiDrawIndexedIndirect(new MultiDrawIndexedIndirectCommand(arguments, 0, 3)));
                await AssertColumns(pixels, true, true, true, true).ConfigureAwait(false);
            }

            if (renderer.SupportsMultiDrawIndirectCount)
            {
                pixels = columns.Render((ref RenderCommandEncoder e) => e.MultiDrawIndexedIndirectCount(new MultiDrawIndexedIndirectCountCommand(arguments, 0, counts, 0, 3)));
                await AssertColumns(pixels, false, true, true, true).ConfigureAwait(false);
            }
        }
        finally
        {
            renderer.DestroyBuffer(arguments);
            renderer.DestroyBuffer(counts);
        }
    }
}
