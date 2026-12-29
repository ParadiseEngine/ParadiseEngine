using Paradise.Rendering.WebGPU.Internal;
using Paradise.Windowing;
using TUnit.Core;

namespace Paradise.Rendering.WebGPU.Test;

public class BackendSelectionTests
{
    [Test]
    [Arguments(WebGpuBackend.Default, Paradise.WebGPU.BackendType.Undefined)]
    [Arguments(WebGpuBackend.Vulkan, Paradise.WebGPU.BackendType.Vulkan)]
    [Arguments(WebGpuBackend.Direct3D12, Paradise.WebGPU.BackendType.D3D12)]
    [Arguments(WebGpuBackend.Metal, Paradise.WebGPU.BackendType.Metal)]
    public async Task backend_maps_to_the_requested_native_api(WebGpuBackend backend, Paradise.WebGPU.BackendType expected)
    {
        await Assert.That(WebGpuDevice.NativeBackend(backend)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(999)]
    public async Task explicit_factory_rejects_unknown_backends_before_loading_native_libraries(int value)
    {
        await Assert.That(() => WebGpuRenderer.CreateWithBackend(SurfaceDescriptor.Headless(1, 1), (WebGpuBackend)value))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(999)]
    public async Task headless_factory_rejects_unknown_backends_before_loading_native_libraries(int value)
    {
        await Assert.That(() => WebGpuRenderer.CreateHeadlessWithBackend((WebGpuBackend)value))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task existing_zero_and_default_literal_calls_remain_unambiguous()
    {
        // Compilation is the regression check; these factories need not load Dawn.
        Func<WebGpuRenderer>[] factories =
        [
            () => WebGpuRenderer.CreateHeadless(0),
            () => WebGpuRenderer.CreateHeadless(0, 16),
            () => WebGpuRenderer.CreateHeadless(0, 16, default),
            () => new WebGpuRenderer(SurfaceDescriptor.Headless(1, 1), default),
            () => new WebGpuRenderer(SurfaceDescriptor.Headless(1, 1), default, default),
        ];
        await Assert.That(factories.Length).IsEqualTo(5);
    }

    [Test]
    public async Task unavailable_backend_preserves_the_native_error_without_falling_back()
    {
        var backend = OperatingSystem.IsMacOS() ? WebGpuBackend.Direct3D12 : WebGpuBackend.Metal;
        AdapterUnavailableException? failure = null;
        try
        {
            using var renderer = GpuRequirement.Accept(WebGpuRenderer.CreateHeadlessWithBackend(backend));
        }
        catch (AdapterUnavailableException exception)
        {
            failure = exception;
        }
        catch (DllNotFoundException exception)
        {
            GpuRequirement.Skip($"WebGPU native library unavailable: {exception.Message}");
            return;
        }

        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.InnerException!.Message).Contains(nameof(Paradise.WebGPU.RequestAdapterStatus.Unavailable));
        await Assert.That(failure.Message.Contains(WebGpuDevice.NativeBackend(backend).ToString(), StringComparison.Ordinal)).IsTrue();
        await Assert.That(failure.Message.Contains("No fallback was attempted.", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task explicit_vulkan_renderer_reports_vulkan_and_reads_back_a_clear_frame(bool useFactory)
    {
        // A platform fact, not a missing GPU: Dawn on macOS drives Metal only, so this stays a skip
        // even where PARADISE_REQUIRE_GPU turns a missing adapter into a failure.
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            Skip.Test("Dawn has no Vulkan backend on Apple platforms.");
            return;
        }

        WebGpuRenderer renderer;
        try
        {
            renderer = useFactory
                ? GpuRequirement.Accept(WebGpuRenderer.CreateHeadlessWithBackend(WebGpuBackend.Vulkan, 16, 16))
                : GpuRequirement.Accept(WebGpuRenderer.CreateWithBackend(SurfaceDescriptor.Headless(16, 16), WebGpuBackend.Vulkan));
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"Vulkan unavailable on this host: {error.Message}");
            return;
        }

        using (renderer)
        {
            var status = renderer.NativeDevice.GetAdapterInfo(out var adapter);
            await Assert.That(status).IsEqualTo(Paradise.WebGPU.Status.Success);
            await Assert.That(adapter.BackendType).IsEqualTo(Paradise.WebGPU.BackendType.Vulkan);

            renderer.RenderClearFrame(new ColorRgba(1, 0, 0, 1));
            var pixels = renderer.ReadbackColor(out var width, out var height);
            await Assert.That(width).IsEqualTo(16u);
            await Assert.That(height).IsEqualTo(16u);
            await Assert.That(pixels.Length).IsEqualTo(16 * 16 * 4);
            await Assert.That(pixels[0]).IsEqualTo((byte)0);
            await Assert.That(pixels[1]).IsEqualTo((byte)0);
            await Assert.That(pixels[2]).IsEqualTo((byte)255);
            await Assert.That(pixels[3]).IsEqualTo((byte)255);
        }
    }
}
