using System.Buffers;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>A pass of four samples a pixel: its pipelines say so, and its color attachment is averaged into a
/// single-sampled view as it ends.</summary>
public class MultisampleGpuTests
{
    private const uint Size = 64;

    // A white triangle whose long edge is the frame's diagonal, and one that covers a fragment's first two samples only.
    private const string Wgsl = """
        @vertex fn vsMain(@builtin(vertex_index) i : u32) -> @builtin(position) vec4<f32> {
            let corner = vec2<f32>(f32(i & 1u), f32((i >> 1u) & 1u));
            return vec4<f32>(corner * 2.0 - 1.0, 0.5, 1.0);
        }

        @vertex fn vsNear(@builtin(vertex_index) i : u32) -> @builtin(position) vec4<f32> {
            let corner = vec2<f32>(f32(i & 1u), f32((i >> 1u) & 1u));
            return vec4<f32>(corner * 2.0 - 1.0, 0.25, 1.0);
        }

        @vertex fn vsFull(@builtin(vertex_index) i : u32) -> @builtin(position) vec4<f32> {
            let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
            return vec4<f32>(uv * 2.0 - 1.0, 0.5, 1.0);
        }

        @fragment fn fsWhite() -> @location(0) vec4<f32> { return vec4<f32>(1.0); }

        struct Half {
            @location(0) color : vec4<f32>,
            @builtin(sample_mask) samples : u32,
        };

        @fragment fn fsHalf() -> Half { return Half(vec4<f32>(1.0), 3u); }
        """;

    private static WebGpuRenderer? TryCreateHeadlessOrSkip()
    {
        try
        {
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(Size, Size));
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

    private static ShaderProgramDesc Program(string vertex, string fragment) => new(
        [new ShaderModuleDesc(Wgsl, vertex, ShaderStage.Vertex), new ShaderModuleDesc(Wgsl, fragment, ShaderStage.Fragment)],
        new PipelineLayoutDesc([], []),
        []);

    /// <summary>Draws three vertices with four samples a pixel, resolves them into a texture and returns its red
    /// channel, 0 to 1, row by row.</summary>
    private static double[] DrawResolved(WebGpuRenderer renderer, string vertex, string fragment)
    {
        const TextureFormat format = TextureFormat.Rgba8Unorm;
        var pipeline = renderer.CreatePipeline(Program(vertex, fragment), format, sampleCount: 4);
        var samples = renderer.CreateTexture(new TextureDesc("samples", Size, Size, 1, 1, 4, TextureDimension.D2, format, TextureUsage.RenderAttachment));
        var samplesView = renderer.CreateTextureView(new TextureViewDesc("samples-view", samples, TextureViewDimension.D2, 0, 1));
        var resolved = renderer.CreateTexture(new TextureDesc("resolved", Size, Size, 1, 1, 1, TextureDimension.D2, format,
            TextureUsage.RenderAttachment | TextureUsage.TextureBinding));
        var resolvedView = renderer.CreateTextureView(new TextureViewDesc("resolved-view", resolved, TextureViewDimension.D2, 0, 1));
        try
        {
            var passes = new RenderPassDesc[1];
            passes[0] = new RenderPassDesc(colorAttachmentCount: 1);
            passes[0][0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Discard, ColorRgba.Black, samplesView, resolvedView);

            var writer = new ArrayBufferWriter<RenderCommand>(8);
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginPass(0);
            encoder.SetPipeline(pipeline);
            encoder.Draw(new DrawCommand(3, 1, 0, 0));
            encoder.EndPass();
            renderer.SubmitOffscreen(new RenderCommandStream(writer.WrittenMemory, passes));

            var pixels = BlitAndReadback(renderer, resolvedView);
            var bgra = renderer.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb;
            var red = new double[pixels.Length / 4];
            for (var i = 0; i < red.Length; i++) red[i] = pixels[i * 4 + (bgra ? 2 : 0)] / 255.0;
            return red;
        }
        finally
        {
            renderer.DestroyPipeline(pipeline);
            renderer.DestroyTextureView(resolvedView);
            renderer.DestroyTexture(resolved);
            renderer.DestroyTextureView(samplesView);
            renderer.DestroyTexture(samples);
        }
    }

    /// <summary>Copies a texture of the frame's size into the headless backbuffer, texel for texel, and reads that back.</summary>
    private static byte[] BlitAndReadback(WebGpuRenderer renderer, TextureViewHandle source)
    {
        var blit = ShaderProgramLoader.Load(typeof(MultisampleGpuTests).Assembly, "Shaders.computeBlit");
        var pipeline = renderer.CreatePipeline(blit, renderer.ColorFormat);
        var sampler = renderer.CreateSampler(new SamplerDesc(
            "ResolvedSampler", SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerFilterMode.Nearest, SamplerFilterMode.Nearest, SamplerFilterMode.Nearest, 1));
        var group = renderer.CreateBindGroup(new BindGroupDesc("ResolvedGroup", blit.Layout.Groups[0],
            new[] { BindGroupEntryDesc.ForTextureView(0, source), BindGroupEntryDesc.ForSampler(1, sampler) }));
        try
        {
            var writer = new ArrayBufferWriter<RenderCommand>(8);
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginPass(0);
            encoder.SetPipeline(pipeline);
            encoder.SetBindGroup(0, group);
            encoder.Draw(new DrawCommand(3, 1, 0, 0));
            encoder.EndPass();

            var pass = new RenderPassDesc(colorAttachmentCount: 1);
            pass[0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, ColorRgba.Black);
            renderer.Submit(new RenderCommandStream(writer.WrittenMemory, new[] { pass }));
            return renderer.ReadbackColor(out _, out _);
        }
        finally
        {
            renderer.DestroyBindGroup(group);
            renderer.DestroySampler(sampler);
            renderer.DestroyPipeline(pipeline);
        }
    }

    /// <summary>Along the triangle's diagonal edge a pixel is neither in nor out: some of its samples are.</summary>
    [Test]
    public async Task an_edge_resolves_to_the_share_of_samples_it_covers()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            var red = DrawResolved(renderer, "vsMain", "fsWhite");
            var between = red.Count(value => value is > 0.1 and < 0.9);
            var inside = red.Count(value => value > 0.9);

            await Assert.That(between).IsGreaterThanOrEqualTo((int)Size / 2);
            await Assert.That(inside).IsGreaterThan((int)(Size * Size) / 3);
            await Assert.That(red.Count(value => value < 0.1)).IsGreaterThan((int)(Size * Size) / 3);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>A fragment stage picks its samples, which is how coverage is drawn without blending.</summary>
    [Test]
    public async Task a_fragment_that_covers_two_samples_of_four_resolves_to_half()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            var red = DrawResolved(renderer, "vsFull", "fsHalf");

            await Assert.That(red.Min()).IsEqualTo(0.5).Within(0.02);
            await Assert.That(red.Max()).IsEqualTo(0.5).Within(0.02);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>A depth prepass of a multisampled pass: what it wrote hides the color drawn behind it afterwards.</summary>
    [Test]
    public async Task a_depth_only_pipeline_of_four_samples_fills_the_depth_a_multisampled_pass_tests()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        const TextureFormat format = TextureFormat.Rgba8Unorm, depthFormat = TextureFormat.Depth32Float;
        var prepass = renderer.CreateDepthOnlyPipeline(
            new ShaderProgramDesc([new ShaderModuleDesc(Wgsl, "vsNear", ShaderStage.Vertex)], new PipelineLayoutDesc([], []), []),
            depthFormat, ReadOnlyMemory<VertexBufferLayoutDesc>.Empty, sampleCount: 4);
        var color = renderer.CreatePipeline(Program("vsFull", "fsWhite"), format, depthStencilFormat: depthFormat, depthWriteEnabled: false, sampleCount: 4);
        var samples = renderer.CreateTexture(new TextureDesc("samples", Size, Size, 1, 1, 4, TextureDimension.D2, format, TextureUsage.RenderAttachment));
        var samplesView = renderer.CreateTextureView(new TextureViewDesc("samples-view", samples, TextureViewDimension.D2, 0, 1));
        var depth = renderer.CreateTexture(new TextureDesc("depth", Size, Size, 1, 1, 4, TextureDimension.D2, depthFormat, TextureUsage.RenderAttachment));
        var resolved = renderer.CreateTexture(new TextureDesc("resolved", Size, Size, 1, 1, 1, TextureDimension.D2, format,
            TextureUsage.RenderAttachment | TextureUsage.TextureBinding));
        var resolvedView = renderer.CreateTextureView(new TextureViewDesc("resolved-view", resolved, TextureViewDimension.D2, 0, 1));
        try
        {
            var passes = new RenderPassDesc[2];
            passes[0] = new RenderPassDesc(colorAttachmentCount: 0, new DepthAttachmentDesc(depth, LoadOp.Clear, StoreOp.Store, 1f));
            passes[1] = new RenderPassDesc(colorAttachmentCount: 1, new DepthAttachmentDesc(depth, LoadOp.Load, StoreOp.Discard, 1f));
            passes[1][0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Discard, ColorRgba.Black, samplesView, resolvedView);

            var writer = new ArrayBufferWriter<RenderCommand>(16);
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginPass(0);
            encoder.SetPipeline(prepass);
            encoder.Draw(new DrawCommand(3, 1, 0, 0));
            encoder.EndPass();
            encoder.BeginPass(1);
            encoder.SetPipeline(color);
            encoder.Draw(new DrawCommand(3, 1, 0, 0));
            encoder.EndPass();
            renderer.SubmitOffscreen(new RenderCommandStream(writer.WrittenMemory, passes));

            var pixels = BlitAndReadback(renderer, resolvedView);
            var bgra = renderer.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb;
            var hidden = 0;
            var shown = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var red = pixels[i + (bgra ? 2 : 0)];
                if (red < 26) hidden++;
                else if (red > 229) shown++;
            }

            await Assert.That(hidden).IsGreaterThan((int)(Size * Size) / 3);
            await Assert.That(shown).IsGreaterThan((int)(Size * Size) / 3);
        }
        finally
        {
            renderer.DestroyPipeline(color);
            renderer.DestroyPipeline(prepass);
            renderer.DestroyTextureView(resolvedView);
            renderer.DestroyTexture(resolved);
            renderer.DestroyTexture(depth);
            renderer.DestroyTextureView(samplesView);
            renderer.DestroyTexture(samples);
            renderer.Dispose();
        }
    }

    [Test]
    public async Task a_pipeline_has_one_sample_or_four()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            await Assert.That(renderer.SupportsMultisampling).IsTrue();
            await Assert.That(() => renderer.CreatePipeline(Program("vsFull", "fsWhite"), TextureFormat.Rgba8Unorm, sampleCount: 2))
                .ThrowsExactly<ArgumentOutOfRangeException>();
            await Assert.That(() => renderer.CreateDepthOnlyPipeline(Program("vsFull", "fsWhite"), TextureFormat.Depth32Float,
                    ReadOnlyMemory<VertexBufferLayoutDesc>.Empty, sampleCount: 8))
                .ThrowsExactly<ArgumentOutOfRangeException>();
        }
        finally
        {
            renderer.Dispose();
        }
    }
}
