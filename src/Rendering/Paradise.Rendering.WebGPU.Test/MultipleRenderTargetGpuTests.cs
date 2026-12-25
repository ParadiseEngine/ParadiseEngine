using System.Buffers;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>A pass with several color attachments: each attachment receives the fragment output of
/// its own location.</summary>
public class MultipleRenderTargetGpuTests
{
    private const string Wgsl = """
        @vertex fn vsMain(@builtin(vertex_index) i : u32) -> @builtin(position) vec4<f32> {
            let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
            return vec4<f32>(uv * 2.0 - 1.0, 0.5, 1.0);
        }

        struct Targets {
            @location(0) red : vec4<f32>,
            @location(1) green : vec4<f32>,
            @location(2) blue : vec4<f32>,
        };

        @fragment fn fsTargets() -> Targets {
            return Targets(vec4<f32>(1.0, 0.0, 0.0, 1.0), vec4<f32>(0.0, 1.0, 0.0, 1.0), vec4<f32>(0.0, 0.0, 1.0, 1.0));
        }
        """;

    private static WebGpuRenderer? TryCreateHeadlessOrSkip()
    {
        try
        {
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(64, 64));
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

    /// <summary>Draws one full-screen triangle into three attachments, the backbuffer at
    /// <paramref name="backbufferSlot"/> and offscreen textures in the others, and returns the
    /// backbuffer's mean color.</summary>
    private static (double R, double G, double B) Draw(WebGpuRenderer renderer, int backbufferSlot)
    {
        var program = new ShaderProgramDesc(
            [new ShaderModuleDesc(Wgsl, "vsMain", ShaderStage.Vertex), new ShaderModuleDesc(Wgsl, "fsTargets", ShaderStage.Fragment)],
            new PipelineLayoutDesc([], []),
            []);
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
                        $"mrt-{slot}", 64, 64, 1, 1, 1, TextureDimension.D2, formats[slot], TextureUsage.RenderAttachment));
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

            var pixels = renderer.ReadbackColor(out _, out _);
            var bgra = renderer.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb;
            double r = 0, g = 0, b = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                r += pixels[i + (bgra ? 2 : 0)];
                g += pixels[i + 1];
                b += pixels[i + (bgra ? 0 : 2)];
            }
            var count = pixels.Length / 4 * 255.0;
            return (r / count, g / count, b / count);
        }
        finally
        {
            renderer.DestroyPipeline(pipeline);
            foreach (var view in views) renderer.DestroyTextureView(view);
            foreach (var texture in textures) renderer.DestroyTexture(texture);
        }
    }

    [Test]
    [Arguments(0, 1.0, 0.0, 0.0)]
    [Arguments(1, 0.0, 1.0, 0.0)]
    [Arguments(2, 0.0, 0.0, 1.0)]
    public async Task each_attachment_receives_its_own_fragment_output(int backbufferSlot, double r, double g, double b)
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            var color = Draw(renderer, backbufferSlot);
            await Assert.That(color.R).IsEqualTo(r).Within(0.02);
            await Assert.That(color.G).IsEqualTo(g).Within(0.02);
            await Assert.That(color.B).IsEqualTo(b).Within(0.02);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task a_pipeline_takes_at_most_eight_color_targets()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            var program = new ShaderProgramDesc(
                [new ShaderModuleDesc(Wgsl, "vsMain", ShaderStage.Vertex), new ShaderModuleDesc(Wgsl, "fsTargets", ShaderStage.Fragment)],
                new PipelineLayoutDesc([], []),
                []);
            var nine = new TextureFormat[RenderPassDesc.MaxColorAttachments];
            Array.Fill(nine, TextureFormat.Rgba8Unorm);
            await Assert.That(() => renderer.CreatePipeline(program, renderer.ColorFormat, additionalColorFormats: nine))
                .ThrowsExactly<ArgumentException>();
        }
        finally
        {
            renderer.Dispose();
        }
    }
}
