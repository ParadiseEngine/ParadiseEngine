namespace Paradise.Rendering.Vulkan.Test;

/// <summary>Creates renderers for the suite, skipping where no Vulkan 1.3 device exists unless the run requires one.</summary>
internal static class VulkanTest
{
    public static VulkanRenderer? CreateOrSkip(uint width = 32, uint height = 32, VulkanRendererOptions? options = null)
    {
        try
        {
            return GpuRequirement.Accept(VulkanRenderer.CreateHeadless(options ?? new VulkanRendererOptions(), width, height));
        }
        catch (VulkanUnavailableException ex)
        {
            GpuRequirement.Skip($"No Vulkan 1.3 device on this host: {ex.Message}");
            return null;
        }
        catch (DllNotFoundException ex)
        {
            GpuRequirement.Skip($"A Vulkan native library is not loadable on this host: {ex.Message}");
            return null;
        }
    }

    public static ShaderProgramDesc Load(string name) =>
        ShaderProgramLoader.Load(typeof(VulkanTest).Assembly, "Shaders." + name);

    public static BindGroupLayoutDesc Group(ShaderProgramDesc program, uint index)
    {
        foreach (var group in program.Layout.Groups)
            if (group.GroupIndex == index) return group;
        throw new InvalidOperationException($"Program reflects no group {index}.");
    }

    public static RenderPassDesc[] BackbufferPass(ColorRgba clear)
    {
        var passes = new RenderPassDesc[1];
        passes[0] = new RenderPassDesc(1);
        passes[0][0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, clear);
        return passes;
    }

    /// <summary>The B8G8R8A8 pixel at (<paramref name="x"/>, <paramref name="y"/>) as (r, g, b).</summary>
    public static (byte R, byte G, byte B) Pixel(byte[] pixels, uint width, uint x, uint y)
    {
        var i = (int)((y * width + x) * 4);
        return (pixels[i + 2], pixels[i + 1], pixels[i]);
    }
}
