using System.Buffers;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>A pass with several color attachments: each attachment receives the fragment output of
/// its own location, as on the WebGPU backends.</summary>
public class MultipleRenderTargetGpuTests
{
    /// <summary>Draws into three attachments, the backbuffer at <paramref name="backbufferSlot"/> and
    /// offscreen textures in the others, and returns the backbuffer's color at its center.</summary>
    private static (byte R, byte G, byte B) Draw(VulkanRenderer renderer, int backbufferSlot)
    {
        var program = VulkanTest.Load("multipleTargets");
        var formats = new TextureFormat[3];
        for (var slot = 0; slot < 3; slot++)
            formats[slot] = slot == backbufferSlot ? renderer.ColorFormat : slot == 1 ? TextureFormat.Rgba16Float : TextureFormat.Rgba8Unorm;
        var pipeline = renderer.CreatePipeline(program, formats[0], additionalColorFormats: formats.AsMemory(1));
        var textures = new List<TextureHandle>();
        var views = new List<TextureViewHandle>();
        try
        {
            var passes = new RenderPassDesc[1];
            passes[0] = new RenderPassDesc(colorAttachmentCount: 3);
            for (var slot = 0; slot < 3; slot++)
            {
                var view = default(TextureViewHandle);
                if (slot != backbufferSlot)
                {
                    var texture = renderer.CreateTexture(new TextureDesc(
                        $"mrt-{slot}", 32, 32, 1, 1, 1, TextureDimension.D2, formats[slot], TextureUsage.RenderAttachment));
                    textures.Add(texture);
                    view = renderer.CreateTextureView(new TextureViewDesc($"mrt-{slot}-view", texture, TextureViewDimension.D2, 0, 1));
                    views.Add(view);
                }
                passes[0][slot] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, ColorRgba.Black, view);
            }

            var writer = new ArrayBufferWriter<RenderCommand>(8);
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginPass(0);
            encoder.SetPipeline(pipeline);
            encoder.Draw(new DrawCommand(3, 1, 0, 0));
            encoder.EndPass();
            renderer.Submit(new RenderCommandStream(writer.WrittenMemory, passes));
            var pixels = renderer.ReadbackColor(out var width, out _);
            return VulkanTest.Pixel(pixels, width, 16, 16);
        }
        finally
        {
            renderer.DestroyPipeline(pipeline);
            foreach (var view in views) renderer.DestroyTextureView(view);
            foreach (var texture in textures) renderer.DestroyTexture(texture);
        }
    }

    [Test]
    [Arguments(0, 255, 0, 0)]
    [Arguments(1, 0, 255, 0)]
    [Arguments(2, 0, 0, 255)]
    public async Task each_attachment_receives_its_own_fragment_output(int backbufferSlot, int r, int g, int b)
    {
        using var renderer = VulkanTest.CreateOrSkip(32, 32);
        if (renderer is null) return;

        await Assert.That(Draw(renderer, backbufferSlot)).IsEqualTo(((byte)r, (byte)g, (byte)b));
    }

    [Test]
    public async Task a_pipeline_takes_at_most_eight_color_targets()
    {
        using var renderer = VulkanTest.CreateOrSkip(32, 32);
        if (renderer is null) return;

        var nine = new TextureFormat[RenderPassDesc.MaxColorAttachments];
        Array.Fill(nine, TextureFormat.Rgba8Unorm);
        await Assert.That(() => renderer.CreatePipeline(VulkanTest.Load("multipleTargets"), renderer.ColorFormat, additionalColorFormats: nine))
            .ThrowsExactly<ArgumentException>();
    }
}
