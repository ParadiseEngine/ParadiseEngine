namespace Paradise.Rendering.WebGPU;

/// <summary>How a <see cref="WebGpuRenderer"/> is created.</summary>
public sealed record WebGpuRendererOptions
{
    /// <summary>The native graphics API Dawn runs on; explicit backends never fall back to another.</summary>
    public WebGpuBackend Backend { get; init; } = WebGpuBackend.Default;

    /// <summary>Configures a window's swapchain so its frames can be captured; see <see cref="WebGpuRenderer.CaptureFrameAsync"/>.</summary>
    public bool AllowCapture { get; init; }

    /// <summary>Requests Dawn's adapter with its <c>allow_unsafe_apis</c> toggle, for multi-draw indirect
    /// (<see cref="IRenderer.SupportsMultiDrawIndirect"/>) where the adapter offers it; on by default.</summary>
    /// <remarks>Dawn has no narrower switch for multi-draw. The renderer requests no other feature Dawn calls unsafe and
    /// Dawn still validates what it draws, but Dawn no longer refuses binding arrays, timestamps written outside a pass
    /// or shaders that turn off uniformity analysis, which it calls not yet secure. A host that hands Dawn shaders or commands it does
    /// not trust sets it to false; the image is the same, and GPU-driven frames make more calls.</remarks>
    public bool AllowUnsafeApis { get; init; } = true;

    /// <summary>Where Dawn keeps the shaders and pipelines it compiled, and looks for them before compiling;
    /// <see cref="WebGpuDiskPipelineCache.Default"/>, a per-user directory, by default, and null for none.</summary>
    /// <remarks>Without one, Dawn's D3D12 backend compiles every program again for each renderer, which takes
    /// seconds for the PBR renderer with DXC and tens of seconds with FXC. <see cref="WebGpuDiskPipelineCache.For"/> keeps one in another
    /// directory, <see cref="WebGpuPipelineCache"/> only in memory, and a host can implement
    /// <see cref="IWebGpuPipelineCache"/> over its own storage.</remarks>
    public IWebGpuPipelineCache? PipelineCache { get; init; } = WebGpuDiskPipelineCache.Default;

    /// <summary>Holds <see cref="IRenderer.MaxSampledTexturesPerShaderStage"/> to this value where the adapter offers more;
    /// null, the default, takes all the adapter offers. Values below 16, WebGPU's default, are raised to it.</summary>
    /// <remarks>A host sets 16 to run on capable hardware as on the least device.</remarks>
    public uint? MaxSampledTexturesPerShaderStage { get; init; }

    /// <summary>Frames a headless renderer may have submitted and unfinished, from one to four; values outside that
    /// range are clamped. A window's surface paces itself and ignores it.</summary>
    /// <remarks>One by default, so a readback, capture or teardown waits for at most one frame: on a software adapter an
    /// unpaced loop would otherwise queue hundreds. A benchmark raises it to run frames as a swapchain paces them.</remarks>
    public int HeadlessFramesInFlight { get; init; } = 1;

    /// <summary>Builds each pipeline when a submitted stream first binds it, through Dawn's asynchronous creation, two at a
    /// time; on by default. Off, Dawn builds each one in the call that creates it.</summary>
    /// <remarks>
    /// <para>What a frame draws does not change, only when a pipeline is compiled: a stream that binds a pipeline not yet
    /// built waits for it there, while Dawn builds the others the stream binds beside it. FXC takes seconds for the PBR
    /// renderer's largest programs, on one thread, so with it and an empty <see cref="PipelineCache"/> the PBR renderer's
    /// first frame came 2.9 times sooner on an RX 6900 XT (#566). With a filled cache there is little to compile, and
    /// nothing changes.</para>
    /// <para>A pipeline no stream has bound is not built: the first frame that binds one, a feature turned on in play,
    /// waits for it then rather than at start-up, and a renderer is disposed without waiting for builds nobody asked
    /// for. A creation error Dawn reports is reported as before, when the pipeline is first bound rather than created.
    /// <see cref="WebGpuRenderer.PipelineCreations"/> reports a pipeline when it is built.</para>
    /// </remarks>
    public bool ParallelPipelineCreation { get; init; } = true;

    /// <summary>Has Dawn's D3D12 backend compile shaders without optimizing them (its <c>d3d_skip_shader_optimizations</c>
    /// device toggle); off by default. For development builds and shader hot reload, never for a shipping build.</summary>
    /// <remarks>FXC spends most of a cold start optimizing: with an empty <see cref="PipelineCache"/> the PBR renderer's
    /// first frame came 2.8 times sooner with it on an RX 6900 XT (#566), and a reloaded material program's pipelines
    /// compile faster in proportion (#557). The unoptimized code costs GPU time: 4% of the PBR renderer's passes with
    /// every feature on, 18% in its ray-traced ambient occlusion pass, and the image differs from the optimized one by at
    /// most one level in 255. What it compiles is cached under other keys than optimized code. Other backends ignore
    /// it.</remarks>
    public bool SkipShaderOptimizations { get; init; }

    /// <summary>Which compiler Dawn's D3D12 backend hands its HLSL to (its <c>use_dxc</c> toggle): true for DXC, false for
    /// FXC, and null, the default, for what the Dawn library chooses, which is DXC where the library was built with it.</summary>
    /// <remarks>On win-x64 Paradise.WebGPU.Native, which this package depends on, puts Microsoft's <c>dxcompiler.dll</c> and
    /// <c>dxil.dll</c> beside Dawn in the build and publish output; Dawn finds them only there.
    /// What one compiler compiled is cached under other keys than the other's. Other backends ignore it.</remarks>
    public bool? UseDxc { get; init; }
}
