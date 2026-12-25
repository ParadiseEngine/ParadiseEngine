using System.Buffers;

namespace Paradise.Rendering.WebGPU.Test;

public class MultiDrawIndirectTests
{
    private static WebGpuRenderer? Create(WebGpuRendererOptions options)
    {
        try { return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(options, 8, 8)); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    [Test]
    public async Task without_unsafe_apis_the_device_has_no_multi_draw_and_refuses_the_command()
    {
        using var renderer = Create(new WebGpuRendererOptions());
        if (renderer is null) return;
        await Assert.That(renderer.SupportsMultiDrawIndirect).IsFalse();
        var arguments = renderer.CreateBuffer(new BufferDesc("MultiDrawArguments", 40, BufferUsage.Indirect | BufferUsage.Storage));
        try
        {
            var writer = new ArrayBufferWriter<RenderCommand>();
            var encoder = new RenderCommandEncoder(writer);
            var pass = new RenderPassDesc(1, null);
            pass[0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, new ColorRgba(0, 0, 0, 1));
            encoder.BeginPass(0);
            encoder.MultiDrawIndexedIndirect(new MultiDrawIndexedIndirectCommand(arguments, 0, 2));
            encoder.EndPass();
            var stream = new RenderCommandStream(writer.WrittenMemory, new[] { pass });
            await Assert.That(() => renderer.Submit(in stream)).Throws<NotSupportedException>();
        }
        finally
        {
            renderer.DestroyBuffer(arguments);
        }
    }

    [Test]
    public async Task an_instance_with_unsafe_apis_creates_a_working_device()
    {
        using var renderer = Create(new WebGpuRendererOptions { AllowUnsafeApis = true });
        if (renderer is null) return;
        renderer.RenderClearFrame(new ColorRgba(0, 1, 0, 1));
        var pixels = renderer.ReadbackColor(out _, out _);
        await Assert.That(pixels[1]).IsEqualTo((byte)255);
        await Assert.That(pixels[0] + pixels[2]).IsEqualTo(0);
    }
}
