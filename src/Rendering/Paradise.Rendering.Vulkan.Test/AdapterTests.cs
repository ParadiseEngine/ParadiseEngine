using Paradise.Rendering.Vulkan.Internal;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>The physical device as <see cref="IRenderer.Adapter"/> reports it, which <c>PARADISE_REQUIRE_GPU=hardware</c>
/// reads (#595).</summary>
public class AdapterTests
{
    [Test]
    [Arguments(VkPhysicalDeviceType.DiscreteGpu, GpuAdapterType.Discrete, false)]
    [Arguments(VkPhysicalDeviceType.IntegratedGpu, GpuAdapterType.Integrated, false)]
    [Arguments(VkPhysicalDeviceType.VirtualGpu, GpuAdapterType.Virtual, false)]
    [Arguments(VkPhysicalDeviceType.Cpu, GpuAdapterType.Cpu, true)]
    [Arguments(VkPhysicalDeviceType.Other, GpuAdapterType.Unknown, false)]
    public async Task vulkans_device_type_carries_over(VkPhysicalDeviceType reported, GpuAdapterType type, bool software)
    {
        var adapter = VulkanDevice.Describe("Some device", "Some driver", reported);

        await Assert.That(adapter.Type).IsEqualTo(type);
        await Assert.That(adapter.IsSoftware).IsEqualTo(software);
        await Assert.That(adapter.Backend).IsEqualTo("Vulkan");
        await Assert.That(adapter.Name).IsEqualTo("Some device");
        await Assert.That(adapter.Driver).IsEqualTo("Some driver");
    }

    [Test]
    public async Task lavapipe_and_dozen_on_warp_are_software_and_dozen_on_a_gpu_is_not()
    {
        var lavapipe = VulkanDevice.Describe("llvmpipe (LLVM 20.1.2, 256 bits)", "llvmpipe, Mesa 25.0.7", VkPhysicalDeviceType.Cpu);
        var dozenOnWarp = VulkanDevice.Describe("Microsoft Direct3D12 (Microsoft Basic Render Driver)", "Dozen, Mesa 25.0.7", VkPhysicalDeviceType.Cpu);
        var untypedWarp = VulkanDevice.Describe("Microsoft Direct3D12 (Microsoft Basic Render Driver)", "Dozen, Mesa 25.0.7", VkPhysicalDeviceType.Other);
        var dozenOnGpu = VulkanDevice.Describe("Microsoft Direct3D12 (AMD Radeon RX 6900 XT)", "Dozen, Mesa 25.0.7", VkPhysicalDeviceType.DiscreteGpu);

        await Assert.That(lavapipe.IsSoftware).IsTrue();
        await Assert.That(dozenOnWarp.IsSoftware).IsTrue();
        await Assert.That(untypedWarp.IsSoftware).IsTrue();
        await Assert.That(dozenOnGpu.IsSoftware).IsFalse();
    }

    [Test]
    public async Task a_renderer_reports_its_physical_device_and_driver()
    {
        using var renderer = VulkanTest.CreateOrSkip(8, 8);
        if (renderer is null) return;

        var adapter = renderer.Adapter;
        Console.WriteLine(adapter);
        await Assert.That(adapter.Backend).IsEqualTo("Vulkan");
        await Assert.That(adapter.Name).IsEqualTo(renderer.DeviceName);
        await Assert.That(adapter.Name.Length).IsGreaterThan(0);
        // VkPhysicalDeviceDriverProperties is core in Vulkan 1.2, which every device the backend accepts has.
        await Assert.That(adapter.Driver.Length).IsGreaterThan(0);
        await Assert.That(((IRenderer)renderer).Adapter).IsEqualTo(adapter);
    }
}
