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
}
