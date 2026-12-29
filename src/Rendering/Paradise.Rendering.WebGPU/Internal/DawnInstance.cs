using Paradise.WebGPU;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Creates the Dawn instances the backend runs on.</summary>
internal static class DawnInstance
{
    /// <summary>An instance with timed waits, which the caller releases.</summary>
    /// <remarks>Dawn looks for the libraries of its backends beside its own and by name alone, which on Windows leaves
    /// System32 out: without that folder it finds neither <c>vulkan-1.dll</c>, its Vulkan backend, nor
    /// <c>d3dcompiler_47.dll</c>, FXC (<see cref="WebGpuRendererOptions.UseDxc"/>).</remarks>
    public static Instance Create()
    {
        var descriptor = new InstanceDescriptor { RequiredFeatures = [InstanceFeatureName.TimedWaitAny] };
        var instance = OperatingSystem.IsWindows()
            ? Wgpu.CreateInstance(descriptor, new DawnInstanceDescriptor
            {
                AdditionalRuntimeSearchPaths = [Environment.SystemDirectory + Path.DirectorySeparatorChar],
            })
            : Wgpu.CreateInstance(descriptor);
        return instance != default ? instance : throw new InvalidOperationException("Dawn refused to create an instance.");
    }
}
