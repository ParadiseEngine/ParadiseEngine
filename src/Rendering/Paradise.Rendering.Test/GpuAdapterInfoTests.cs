namespace Paradise.Rendering.Test;

/// <summary>Which adapters count as software (#595): by the type the backend reports, and by name only where the type
/// says nothing.</summary>
public class GpuAdapterInfoTests
{
    [Test]
    // A GPU, and WARP, which Dawn's D3D12 backend hands out when the GPU is down. The drivers are examples.
    [Arguments(GpuAdapterType.Discrete, "AMD Radeon RX 6900 XT", "D3D12 driver version 32.0.21025.10016", false)]
    [Arguments(GpuAdapterType.Cpu, "Microsoft Basic Render Driver", "D3D12 driver version 10.0.26100.4202", true)]
    [Arguments(GpuAdapterType.Cpu, "llvmpipe (LLVM 20.1.2, 256 bits)", "llvmpipe, Mesa 25.0.7", true)]
    [Arguments(GpuAdapterType.Cpu, "SwiftShader Device (Subzero)", "SwiftShader driver", true)]
    [Arguments(GpuAdapterType.Integrated, "Intel(R) UHD Graphics 730", "", false)]
    [Arguments(GpuAdapterType.Integrated, "Apple M1", "Metal driver on macOS Version 15.5", false)]
    // A type that says nothing: the name decides.
    [Arguments(GpuAdapterType.Unknown, "Microsoft Basic Render Driver", "", true)]
    [Arguments(GpuAdapterType.Unknown, "llvmpipe (LLVM 20.1.2, 256 bits)", "", true)]
    [Arguments(GpuAdapterType.Unknown, "Some adapter", "lavapipe, Mesa 25.0.7", true)]
    [Arguments(GpuAdapterType.Unknown, "Google SwiftShader", "", true)]
    [Arguments(GpuAdapterType.Unknown, "WARP", "", true)]
    [Arguments(GpuAdapterType.Unknown, "softpipe", "", true)]
    [Arguments(GpuAdapterType.Unknown, "AMD Radeon RX 6900 XT", "", false)]
    [Arguments(GpuAdapterType.Unknown, "Apple Paravirtual device", "", false)]
    [Arguments(GpuAdapterType.Unknown, "", "", false)]
    [Arguments(GpuAdapterType.Virtual, "Virtio-GPU Venus (AMD Radeon RX 6900 XT)", "venus, Mesa 25.0.7", false)]
    [Arguments(GpuAdapterType.Virtual, "Virtio-GPU Venus (llvmpipe (LLVM 20.1.2, 256 bits))", "venus, Mesa 25.0.7", true)]
    public async Task an_adapter_is_software_by_its_type_and_by_its_name_where_the_type_says_nothing(
        GpuAdapterType type, string name, string driver, bool software)
    {
        var adapter = new GpuAdapterInfo("Dawn on D3D12", name, driver, type);

        await Assert.That(adapter.IsSoftware).IsEqualTo(software);
    }

    [Test]
    public async Task a_reported_gpu_type_outweighs_a_software_sounding_name()
    {
        // Dozen names its devices "Microsoft Direct3D12 (...)", and a GPU's marketing name may hold any word.
        var named = new GpuAdapterInfo("Vulkan", "Warp Speed 9000 software adapter", "", GpuAdapterType.Discrete);
        var cpu = new GpuAdapterInfo("Vulkan", "AMD Radeon RX 6900 XT", "", GpuAdapterType.Cpu);

        await Assert.That(named.IsSoftware).IsFalse();
        await Assert.That(cpu.IsSoftware).IsTrue();
    }

    [Test]
    [Arguments("Microsoft Basic Render Driver", true)]
    [Arguments("MICROSOFT BASIC RENDER DRIVER", true)]
    [Arguments("Microsoft Direct3D12 (Microsoft Basic Render Driver)", true)]
    [Arguments("llvmpipe (LLVM 20.1.2, 256 bits)", true)]
    [Arguments("Mesa/X.org, lavapipe", true)]
    [Arguments("SwiftShader Device (LLVM 10.0.0)", true)]
    [Arguments("D3D12 WARP", true)]
    // Whole words only.
    [Arguments("Warpdrive GTX", false)]
    [Arguments("Timewarp 2", false)]
    [Arguments("Microsoft Direct3D12 (AMD Radeon RX 6900 XT)", false)]
    [Arguments("NVIDIA GeForce RTX 4090", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task a_name_is_a_software_rasterizers_whatever_its_case_and_only_as_a_whole_word(string? text, bool software)
    {
        await Assert.That(GpuAdapterInfo.NamesSoftware(text)).IsEqualTo(software);
    }

    [Test]
    public async Task the_description_names_the_backend_the_adapter_its_driver_and_its_kind()
    {
        var warp = new GpuAdapterInfo("Dawn on D3D12", "Microsoft Basic Render Driver", "D3D12 driver version 10.0.26100.4202", GpuAdapterType.Cpu);
        var bare = new GpuAdapterInfo("Vulkan", "AMD Radeon RX 6900 XT", "", GpuAdapterType.Discrete);

        await Assert.That(warp.ToString())
            .IsEqualTo("Dawn on D3D12, Microsoft Basic Render Driver, driver D3D12 driver version 10.0.26100.4202, Cpu, software");
        await Assert.That(bare.ToString()).IsEqualTo("Vulkan, AMD Radeon RX 6900 XT, Discrete, hardware");
    }

    [Test]
    [Arguments(GpuAdapterType.Unknown, "", false)]
    [Arguments(GpuAdapterType.Unknown, "AMD Radeon RX 6900 XT", true)]
    [Arguments(GpuAdapterType.Discrete, "", true)]
    [Arguments(GpuAdapterType.Cpu, "", true)]
    [Arguments(GpuAdapterType.Virtual, "", true)]
    public async Task an_adapter_is_identified_by_a_type_or_a_name(GpuAdapterType type, string name, bool identified)
    {
        await Assert.That(new GpuAdapterInfo("Dawn", name, "", type).IsIdentified).IsEqualTo(identified);
    }

    [Test]
    public async Task an_adapter_with_neither_type_nor_name_is_described_as_unidentified_not_as_hardware()
    {
        var unidentified = new GpuAdapterInfo("Dawn", "", "", GpuAdapterType.Unknown);

        await Assert.That(unidentified.IsSoftware).IsFalse();
        await Assert.That(unidentified.ToString()).IsEqualTo("Dawn, unnamed adapter, Unknown, unidentified");
    }
}
