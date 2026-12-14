namespace Paradise.Rendering.WebGPU;

/// <summary>How a <see cref="WebGpuRenderer"/> is created.</summary>
public sealed record WebGpuRendererOptions
{
    /// <summary>The native graphics API Dawn runs on; explicit backends never fall back to another.</summary>
    public WebGpuBackend Backend { get; init; } = WebGpuBackend.Default;

    /// <summary>Configures a window's swapchain so its frames can be captured; see <see cref="WebGpuRenderer.CaptureFrameAsync"/>.</summary>
    public bool AllowCapture { get; init; }

    /// <summary>Creates the Dawn instance with its <c>allow_unsafe_apis</c> toggle, which exposes experimental
    /// features such as multi-draw indirect (<see cref="IRenderer.SupportsMultiDrawIndirect"/>).</summary>
    /// <remarks>Off by default and a host's explicit choice: the toggle also lifts Dawn's guards on every
    /// other API it calls unsafe, which are experimental and not validated as strictly.</remarks>
    public bool AllowUnsafeApis { get; init; }

    /// <summary>Where Dawn keeps the shaders and pipelines it compiled, and looks for them before compiling;
    /// <see cref="WebGpuDiskPipelineCache.Default"/>, a per-user directory, by default, and null for none.</summary>
    /// <remarks>Without one, Dawn's D3D12 backend compiles every program through FXC again for each renderer, which
    /// takes tens of seconds for the PBR renderer. <see cref="WebGpuDiskPipelineCache.For"/> keeps one in another
    /// directory, <see cref="WebGpuPipelineCache"/> only in memory, and a host can implement
    /// <see cref="IWebGpuPipelineCache"/> over its own storage.</remarks>
    public IWebGpuPipelineCache? PipelineCache { get; init; } = WebGpuDiskPipelineCache.Default;

    /// <summary>Frames a headless renderer may have submitted and unfinished, from one to four; values outside that
    /// range are clamped. A window's surface paces itself and ignores it.</summary>
    /// <remarks>One by default, so a readback, capture or teardown waits for at most one frame: on a software adapter an
    /// unpaced loop would otherwise queue hundreds. A benchmark raises it to run frames as a swapchain paces them.</remarks>
    public int HeadlessFramesInFlight { get; init; } = 1;
}
