using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>The Dawn library built with DXC (<c>third_party/dawn</c>) is the one a win-x64 process runs.</summary>
public class VendoredDawnTests
{
    /// <remarks>WebGPUSharp's own library never loads <c>dxcompiler.dll</c>, so the loaded module shows both that the
    /// library was replaced and that Dawn found the compiler beside it.</remarks>
    [Test]
    public async Task d3d12_devices_load_the_vendored_dxc()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Skip.Test("third_party/dawn holds win-x64 libraries only.");
            return;
        }

        var vendored = typeof(VendoredDawnTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(metadata => metadata.Key == "ParadiseDawnDxc").Value;
        if (vendored != "true")
        {
            Skip.Test("Built with ParadiseDawnDxc=false, which keeps WebGPUSharp's library.");
            return;
        }

        WebGpuRenderer renderer;
        try
        {
            renderer = GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(
                new WebGpuRendererOptions { Backend = WebGpuBackend.Direct3D12, PipelineCache = null, UseDxc = true }, 16, 16));
        }
        catch (AdapterUnavailableException ex)
        {
            GpuRequirement.Skip($"No D3D12 adapter available on this host: {ex.Message}");
            return;
        }

        using (renderer)
        {
            using var process = Process.GetCurrentProcess();
            var modules = process.Modules.Cast<ProcessModule>()
                .ToDictionary(module => module.ModuleName, module => module.FileName, StringComparer.OrdinalIgnoreCase);

            await Assert.That(modules.ContainsKey("dxcompiler.dll")).IsTrue();
            await Assert.That(Path.GetDirectoryName(modules["dxcompiler.dll"]))
                .IsEqualTo(Path.GetDirectoryName(modules["webgpu_dawn.dll"]));
        }
    }
}
