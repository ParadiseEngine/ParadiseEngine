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
    /// none by default.</summary>
    /// <remarks>One <see cref="WebGpuPipelineCache"/> shared by a process's renderers compiles each program once.
    /// A host that keeps the cache across runs implements <see cref="IWebGpuPipelineCache"/> over its own storage.</remarks>
    public IWebGpuPipelineCache? PipelineCache { get; init; }
}
