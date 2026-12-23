using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Paradise.Rendering;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

namespace Paradise.Testing;

/// <summary>Creates the renderer a GPU suite runs on: Dawn by default, the native Vulkan backend when
/// <c>PARADISE_RENDER_BACKEND=vulkan</c>.</summary>
/// <remarks>Linked into each GPU test project beside <see cref="GpuRequirement"/>. A missing Vulkan device is reported
/// as <see cref="AdapterUnavailableException"/>, so the suites' existing skip clauses cover both backends.</remarks>
internal static class TestBackend
{
    public const string EnvironmentVariable = "PARADISE_RENDER_BACKEND";

    public static bool IsVulkan =>
        string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "vulkan", StringComparison.OrdinalIgnoreCase);

    // Every Dawn renderer a suite creates compiles the same programs: one cache compiles each once a
    // process. On D3D12, whose compiler takes seconds a large program, that is most of a suite's time.
    private static readonly WebGpuPipelineCache s_pipelineCache = new();
    private static readonly WebGpuRendererOptions s_webGpu = new() { PipelineCache = s_pipelineCache };

    /// <summary>A headless renderer with the selected backend's default capabilities.</summary>
    public static IReadbackRenderer CreateHeadless(uint width, uint height, ILogger? logger = null) =>
        IsVulkan
            ? Vulkan(new VulkanRendererOptions(), width, height, logger)
            : WebGpuRenderer.CreateHeadless(s_webGpu, width, height, logger);

    /// <summary>A headless renderer held to <paramref name="sampledTextures"/> sampled textures a shader stage: on Dawn the
    /// device itself, which then refuses a layout past it; on Vulkan what the renderer reports.</summary>
    public static IReadbackRenderer CreateHeadlessWithTextureLimit(uint sampledTextures, uint width, uint height, ILogger? logger = null) =>
        IsVulkan
            ? Vulkan(new VulkanRendererOptions { MaxSampledTexturesPerShaderStage = sampledTextures }, width, height, logger)
            : WebGpuRenderer.CreateHeadless(s_webGpu with { MaxSampledTexturesPerShaderStage = sampledTextures }, width, height, logger);

    /// <summary>The backend and the adapter it runs on, for a measurement's report.</summary>
    public static string Describe(IReadbackRenderer renderer)
    {
        switch (renderer)
        {
            case WebGpuRenderer webGpu:
                webGpu.NativeDevice.GetAdapterInfo(out var info);
                return $"Dawn on {info.BackendType}, {info.Device} ({info.Description})";
            case VulkanRenderer vulkan:
                return $"Vulkan backend, {vulkan.DeviceName}";
            default:
                return renderer.GetType().Name;
        }
    }

    /// <summary>A headless renderer that offers multi-draw indirect where the backend can: Dawn behind its unsafe-API
    /// switch, Vulkan always.</summary>
    public static IReadbackRenderer CreateHeadlessMultiDraw(uint width, uint height, ILogger? logger = null) =>
        IsVulkan
            ? Vulkan(new VulkanRendererOptions(), width, height, logger)
            : WebGpuRenderer.CreateHeadless(s_webGpu with { AllowUnsafeApis = true }, width, height, logger);

    /// <summary>A headless renderer with only the capabilities Dawn offers by default, so a frame's command stream is
    /// the same on either backend.</summary>
    public static IReadbackRenderer CreateHeadlessBaseline(uint width, uint height, ILogger? logger = null) =>
        IsVulkan
            ? Vulkan(new VulkanRendererOptions { DisabledFeatures = WebGpuEquivalent }, width, height, logger)
            : WebGpuRenderer.CreateHeadless(s_webGpu, width, height, logger);

    /// <summary>The Vulkan features Dawn lacks by default.</summary>
    public const VulkanFeatures WebGpuEquivalent = VulkanFeatures.MultiDrawIndirect | VulkanFeatures.MultiDrawIndirectCount
        | VulkanFeatures.Bindless | VulkanFeatures.AsyncCompute | VulkanFeatures.RayQuery | VulkanFeatures.RayTracingPipeline
        | VulkanFeatures.MeshShaders;

    private static VulkanRenderer Vulkan(VulkanRendererOptions options, uint width, uint height, ILogger? logger)
    {
        try
        {
            return VulkanRenderer.CreateHeadless(options, width, height, logger);
        }
        catch (VulkanUnavailableException error)
        {
            throw new AdapterUnavailableException(error.Message, error);
        }
    }

    /// <summary>Starts collecting the backend's validation errors for <see cref="PopValidationScope"/>.</summary>
    public static void PushValidationScope(IReadbackRenderer renderer)
    {
        switch (renderer)
        {
            case WebGpuRenderer webGpu:
                webGpu.NativeDevice.PushErrorScope(WebGpuSharp.ErrorFilter.Validation);
                break;
            case VulkanRenderer vulkan:
                s_validationBaselines.AddOrUpdate(vulkan, new StrongBox<int>(vulkan.ValidationErrorCount));
                break;
        }
    }

    /// <summary>The validation errors since <see cref="PushValidationScope"/>, or an empty string.</summary>
    /// <remarks>Vulkan reports errors only with the validation layer on (<c>PARADISE_VULKAN_VALIDATION=1</c>), and then
    /// also throws them from the next submission.</remarks>
    public static string PopValidationScope(IReadbackRenderer renderer)
    {
        switch (renderer)
        {
            case WebGpuRenderer webGpu:
                return webGpu.NativeDevice.PopErrorScopeSync(5_000_000_000UL).message ?? string.Empty;
            case VulkanRenderer vulkan:
                var baseline = s_validationBaselines.TryGetValue(vulkan, out var box) ? box.Value : 0;
                var errors = vulkan.ValidationErrorCount - baseline;
                return errors > 0 ? $"{errors} Vulkan validation error(s); see the log." : string.Empty;
            default:
                return string.Empty;
        }
    }

    private static readonly ConditionalWeakTable<VulkanRenderer, StrongBox<int>> s_validationBaselines = new();
}
