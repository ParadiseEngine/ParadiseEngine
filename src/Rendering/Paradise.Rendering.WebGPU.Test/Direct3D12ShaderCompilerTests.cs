using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>Dawn's D3D12 backend compiles with the DXC that Paradise.WebGPU.Native puts beside it.</summary>
public class Direct3D12ShaderCompilerTests
{
    /// <remarks>A Dawn that finds no <c>dxcompiler.dll</c> falls back to FXC, or creates no device, without a word.</remarks>
    [Test]
    public async Task d3d12_devices_load_the_dxc_beside_dawn()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Skip.Test("Paradise.WebGPU.Native brings DXC for win-x64 only.");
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
                .GroupBy(module => module.ModuleName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().FileName, StringComparer.OrdinalIgnoreCase);

            await Assert.That(modules.ContainsKey("dxcompiler.dll")).IsTrue();
            await Assert.That(Path.GetDirectoryName(modules["dxcompiler.dll"]))
                .IsEqualTo(Path.GetDirectoryName(modules["webgpu_dawn.dll"]));
        }
    }
}
