using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>With validation on, the layer's errors reach the logger and fail the next submission or readback.</summary>
public class ValidationTests
{
    [Test]
    public async Task a_validation_error_fails_the_next_call()
    {
        var options = new VulkanRendererOptions { Validation = true };
        VulkanRenderer? renderer;
        try
        {
            renderer = VulkanTest.CreateOrSkip(8, 8, options);
        }
        catch (InvalidOperationException error) when (error.Message.Contains("VK_LAYER_KHRONOS_validation", StringComparison.Ordinal))
        {
            GpuRequirement.Skip(error.Message);
            return;
        }
        if (renderer is null) return;
        using var owned = renderer;

        var frame = new ClearFrame(ColorRgba.Black);
        frame.Graph.AddHostPass("invalid", RenderPassEvent.Overlay, new VulkanHostPass(context =>
        {
            // A zero-width viewport is invalid on every device and harmless to every driver.
            var api = Vortice.Vulkan.Vulkan.GetApi(context.Device.Instance, context.Device.Device);
            unsafe
            {
                var viewport = new Vortice.Vulkan.VkViewport { width = 0, height = 8, maxDepth = 1 };
                api.vkCmdSetViewport(context.CommandBuffer, 0, 1, &viewport);
            }
        }), FrameGraph.Backbuffer);

        var thrown = await Assert.That(() =>
        {
            renderer.Submit(frame.Record());
            renderer.ReadbackColor(out _, out _);
        }).Throws<VulkanValidationException>();
        await Assert.That(thrown!.Messages.Count).IsGreaterThan(0);
        await Assert.That(renderer.ValidationErrorCount).IsGreaterThan(0);
    }

    [Test]
    public async Task disposing_a_renderer_that_drew_reports_no_validation_errors()
    {
        var options = new VulkanRendererOptions { Validation = true };
        VulkanRenderer? renderer;
        try
        {
            renderer = VulkanTest.CreateOrSkip(8, 8, options);
        }
        catch (InvalidOperationException error) when (error.Message.Contains("VK_LAYER_KHRONOS_validation", StringComparison.Ordinal))
        {
            GpuRequirement.Skip(error.Message);
            return;
        }
        if (renderer is null) return;

        try
        {
            renderer.PassTimingEnabled = true;
            renderer.Submit(new ClearFrame(ColorRgba.Black).Record());
            renderer.ReadbackColor(out _, out _);
        }
        finally
        {
            renderer.Dispose();
        }

        await Assert.That(renderer.ValidationErrorCount).IsEqualTo(0);
    }
}
