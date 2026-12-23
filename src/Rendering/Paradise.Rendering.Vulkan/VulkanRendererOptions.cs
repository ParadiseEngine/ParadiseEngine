using System;
using Paradise.Rendering.Internal;

namespace Paradise.Rendering.Vulkan;

/// <summary>How a <see cref="VulkanRenderer"/> is created.</summary>
public sealed record VulkanRendererOptions
{
    /// <summary>Configures a window's swapchain so its frames can be captured; see <see cref="VulkanRenderer.CaptureFrameAsync"/>.</summary>
    public bool AllowCapture { get; init; }

    /// <summary>Enables the Khronos validation layer and routes its messages to the renderer's logger.</summary>
    /// <remarks>Defaults to the <c>PARADISE_VULKAN_VALIDATION</c> environment variable (<c>1</c> or <c>true</c>). A
    /// renderer asked for validation fails to start when the layer is not installed, and throws
    /// <see cref="VulkanValidationException"/> from the next submission or readback after the layer reports an error,
    /// so a test suite run with it on fails rather than logging.</remarks>
    public bool Validation { get; init; } = EnvironmentFlag("PARADISE_VULKAN_VALIDATION");

    /// <summary>Selects the first physical device whose name contains this text, ignoring case; null picks the
    /// most capable (discrete, then integrated, virtual and CPU devices).</summary>
    /// <remarks>Defaults to the <c>PARADISE_VULKAN_DEVICE</c> environment variable, which is how a host chooses
    /// lavapipe or Dozen beside a hardware driver.</remarks>
    public string? DeviceName { get; init; } = Environment.GetEnvironmentVariable("PARADISE_VULKAN_DEVICE");

    /// <summary>Optional device features the renderer must not use even where the device offers them, so a host
    /// or test can exercise the fallback path on capable hardware.</summary>
    public VulkanFeatures DisabledFeatures { get; init; }

    /// <summary>Holds <see cref="IRenderer.MaxSampledTexturesPerShaderStage"/> to this value where the device has more;
    /// null, the default, reports what the device has. Values below 16, WebGPU's default, are raised to it.</summary>
    /// <remarks>A host sets 16 to run on capable hardware as on the least WebGPU device. It limits what the renderer
    /// reports, not what the device accepts.</remarks>
    public uint? MaxSampledTexturesPerShaderStage { get; init; }

    /// <summary>Runs as on a Vulkan 1.2 device, with dynamic rendering and synchronization2 through their extensions,
    /// even where the device has Vulkan 1.3: the path Mesa's Dozen takes under WSL2.</summary>
    /// <remarks>Defaults to the <c>PARADISE_VULKAN_1_2</c> environment variable (<c>1</c> or <c>true</c>).</remarks>
    public bool LimitToVulkan12 { get; init; } = EnvironmentFlag("PARADISE_VULKAN_1_2");

    /// <summary>How a window's frames reach the display.</summary>
    public VulkanPresentMode PresentMode { get; init; } = VulkanPresentMode.Fifo;

    /// <summary>Frames the CPU may record ahead of the GPU, from one to four; values outside that range are clamped.</summary>
    public int FramesInFlight { get; init; } = 2;

    /// <summary>Frames a headless renderer may have submitted and unfinished, from one to four; values outside that
    /// range are clamped.</summary>
    /// <remarks>One by default, so a readback, capture or teardown waits for at most one frame: on a software adapter an
    /// unpaced loop would otherwise queue hundreds. A benchmark raises it to run frames as a window's swapchain paces
    /// them (<see cref="FramesInFlight"/>).</remarks>
    public int HeadlessFramesInFlight { get; init; } = 1;

    /// <summary>Where the renderer keeps its <c>VkPipelineCache</c> between runs, a file a device; a per-user directory
    /// by default, and null for none.</summary>
    /// <remarks>Loaded when the renderer is created and saved when it is disposed. A file made by another device,
    /// driver version or build of the format, or damaged, is ignored and replaced. The default is
    /// <c>%LOCALAPPDATA%\Paradise\PipelineCache\vulkan</c> on Windows, or under the directory the
    /// <c>PARADISE_PIPELINE_CACHE</c> environment variable names; <c>off</c> there turns it off.</remarks>
    public string? PipelineCacheDirectory { get; init; } = PipelineCacheFiles.DefaultDirectory("vulkan");

    private static bool EnvironmentFlag(string name) =>
        Environment.GetEnvironmentVariable(name) is "1" or "true" or "TRUE" or "True";
}

/// <summary>Optional Vulkan features, each reported through an <see cref="IRenderer"/> capability when enabled.</summary>
[Flags]
public enum VulkanFeatures
{
    None = 0,
    /// <summary><see cref="IRenderer.SupportsMultiDrawIndirect"/>; indirect first instance stays, as on Dawn without its
    /// unsafe APIs.</summary>
    MultiDrawIndirect = 1 << 0,
    /// <summary><see cref="IRenderer.SupportsMultiDrawIndirectCount"/>.</summary>
    MultiDrawIndirectCount = 1 << 1,
    /// <summary><see cref="IRenderer.SupportsBindless"/>.</summary>
    Bindless = 1 << 2,
    /// <summary><see cref="IRenderer.SupportsAsyncCompute"/>.</summary>
    AsyncCompute = 1 << 3,
    /// <summary><see cref="IRenderer.SupportsRayQuery"/>.</summary>
    RayQuery = 1 << 4,
    /// <summary><see cref="IRenderer.SupportsRayTracingPipeline"/>.</summary>
    RayTracingPipeline = 1 << 5,
    /// <summary><see cref="IRenderer.SupportsMeshShaders"/>.</summary>
    MeshShaders = 1 << 6,
    /// <summary><see cref="IRenderer.SupportsSubgroupOperations"/>.</summary>
    Subgroups = 1 << 7,
    /// <summary><see cref="IRenderer.SupportsShaderInt64Atomics"/>.</summary>
    Int64Atomics = 1 << 8,
    /// <summary>Per-pass GPU timestamps for <see cref="VulkanRenderer.ReadPassTimings"/>.</summary>
    Timestamps = 1 << 9,
    /// <summary>Debug-utils labels on every named pass, for RenderDoc, Nsight and the validation layer's messages.</summary>
    DebugLabels = 1 << 10,
}

/// <summary>How a swapchain presents.</summary>
public enum VulkanPresentMode
{
    /// <summary>Waits for vertical blank; always available.</summary>
    Fifo,
    /// <summary>Replaces the queued frame with the newest; falls back to <see cref="Fifo"/>.</summary>
    Mailbox,
    /// <summary>Presents at once and may tear; falls back to <see cref="Mailbox"/>, then <see cref="Fifo"/>.</summary>
    Immediate,
}
