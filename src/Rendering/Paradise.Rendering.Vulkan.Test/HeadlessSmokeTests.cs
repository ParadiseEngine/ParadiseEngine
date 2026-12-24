using Paradise.Rendering.Graph;
using Paradise.Windowing;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>The headless target end to end: clears, readback order and size, resize, capture and host passes.</summary>
public class HeadlessSmokeTests
{
    [Test]
    public async Task readback_color_returns_tightly_packed_bgra_of_the_cleared_frame()
    {
        const uint w = 40, h = 24;
        using var renderer = VulkanTest.CreateOrSkip(w, h);
        if (renderer is null) return;

        renderer.RenderClearFrame(new ColorRgba(1f, 0f, 0f, 1f));
        var pixels = renderer.ReadbackColor(out var rw, out var rh);

        await Assert.That(rw).IsEqualTo(w);
        await Assert.That(rh).IsEqualTo(h);
        await Assert.That(pixels.Length).IsEqualTo((int)(w * h * 4));
        var idx = (int)((h / 2) * w + (w / 2)) * 4;
        await Assert.That(pixels[idx + 0]).IsLessThan((byte)4);
        await Assert.That(pixels[idx + 1]).IsLessThan((byte)4);
        await Assert.That(pixels[idx + 2]).IsGreaterThan((byte)251);
        await Assert.That(pixels[idx + 3]).IsGreaterThan((byte)251);
    }

    [Test]
    public async Task the_headless_target_is_bgra8_and_resizes()
    {
        using var renderer = VulkanTest.CreateOrSkip(16, 16);
        if (renderer is null) return;

        await Assert.That(renderer.ColorFormat).IsEqualTo(TextureFormat.Bgra8Unorm);
        renderer.Resize(128, 96);
        renderer.RenderClearFrame(ColorRgba.Black);
        renderer.ReadbackColor(out var width, out var height);
        await Assert.That(width).IsEqualTo(128u);
        await Assert.That(height).IsEqualTo(96u);
    }

    [Test]
    public async Task many_frames_run_without_waiting_for_each()
    {
        using var renderer = VulkanTest.CreateOrSkip(32, 32);
        if (renderer is null) return;

        for (var i = 0; i < 64; i++) renderer.RenderClearFrame(new ColorRgba(i / 64f, 0f, 0f, 1f));
        var pixels = renderer.ReadbackColor(out _, out _);
        await Assert.That((int)pixels[2]).IsGreaterThan(240);
    }

    [Test]
    public async Task capture_frame_async_returns_the_frame_that_was_drawn()
    {
        using var renderer = VulkanTest.CreateOrSkip(16, 8);
        if (renderer is null) return;

        await Assert.That(renderer.CanCaptureFrame).IsTrue();
        var first = renderer.CaptureFrameAsync();
        var second = renderer.CaptureFrameAsync();
        renderer.RenderClearFrame(new ColorRgba(0f, 0f, 1f, 1f));
        var image = await first.ConfigureAwait(false);
        var again = await second.ConfigureAwait(false);

        await Assert.That(image.Width).IsEqualTo(16u);
        await Assert.That(image.Height).IsEqualTo(8u);
        await Assert.That(image.Pixels[0]).IsEqualTo((byte)255);
        await Assert.That(image.Pixels[2]).IsEqualTo((byte)0);
        await Assert.That(again.Pixels.AsSpan().SequenceEqual(image.Pixels)).IsTrue();
    }

    [Test]
    public async Task disposal_faults_a_request_no_frame_will_serve()
    {
        var renderer = VulkanTest.CreateOrSkip(8, 8);
        if (renderer is null) return;

        var pending = renderer.CaptureFrameAsync();
        renderer.Dispose();

        await Assert.That(async () => await pending.ConfigureAwait(false)).Throws<ObjectDisposedException>();
        await Assert.That(() => renderer.CaptureFrameAsync()).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task a_headless_descriptor_builds_the_same_renderer_as_create_headless()
    {
        VulkanRenderer renderer;
        try
        {
            renderer = GpuRequirement.Accept(VulkanRenderer.Create(SurfaceDescriptor.Headless(48, 24)));
        }
        catch (VulkanUnavailableException error)
        {
            GpuRequirement.Skip($"No Vulkan device on this host: {error.Message}");
            return;
        }
        using var owned = renderer;
        renderer.RenderClearFrame(ColorRgba.Black);
        var pixels = renderer.ReadbackColor(out var width, out var height);
        await Assert.That(width).IsEqualTo(48u);
        await Assert.That(height).IsEqualTo(24u);
        await Assert.That(pixels.Length).IsEqualTo(48 * 24 * 4);
    }

    [Test]
    public async Task a_frame_that_fails_while_recording_leaves_the_renderer_usable()
    {
        using var renderer = VulkanTest.CreateOrSkip(16, 16);
        if (renderer is null) return;
        renderer.PassTimingEnabled = renderer.SupportsPassTiming;
        var failing = new ClearFrame(new ColorRgba(1, 0, 0, 1));
        failing.Graph.AddHostPass("fails", RenderPassEvent.Overlay,
            new VulkanHostPass(_ => throw new FormatException("The host pass failed.")), FrameGraph.Backbuffer);
        var failures = 0;
        for (var frame = 0; frame < 6; frame++)
        {
            try
            {
                renderer.Submit(failing.Record());
            }
            catch (FormatException)
            {
                failures++;
            }
        }

        renderer.RenderClearFrame(new ColorRgba(0, 1, 0, 1));
        var pixels = renderer.ReadbackColor(out _, out _);
        await Assert.That(failures).IsEqualTo(6);
        await Assert.That(pixels[1]).IsEqualTo((byte)255);
        await Assert.That(pixels[2]).IsEqualTo((byte)0);
    }

    [Test]
    public async Task host_pass_records_native_commands_at_its_graph_position()
    {
        using var renderer = VulkanTest.CreateOrSkip(16, 16);
        if (renderer is null) return;
        renderer.PassTimingEnabled = true;
        var frame = new ClearFrame(new ColorRgba(1, 0, 0, 1));
        var calls = 0;
        frame.Graph.AddHostPass("native", RenderPassEvent.Overlay, new VulkanHostPass(context =>
        {
            calls++;
            unsafe
            {
                var attachment = new VkRenderingAttachmentInfo
                {
                    imageView = context.TargetView,
                    imageLayout = VkImageLayout.ColorAttachmentOptimal,
                    loadOp = VkAttachmentLoadOp.Clear,
                    storeOp = VkAttachmentStoreOp.Store,
                    clearValue = new VkClearValue(0f, 0f, 1f, 1f),
                };
                var rendering = new VkRenderingInfo
                {
                    renderArea = new VkRect2D { extent = new VkExtent2D { width = context.Width, height = context.Height } },
                    layerCount = 1,
                    colorAttachmentCount = 1,
                    pColorAttachments = &attachment,
                };
                var api = Vortice.Vulkan.Vulkan.GetApi(context.Device.Instance, context.Device.Device);
                if (context.Device.ApiVersion >= Vortice.Vulkan.VkVersion.Version_1_3)
                {
                    api.vkCmdBeginRendering(context.CommandBuffer, &rendering);
                    api.vkCmdEndRendering(context.CommandBuffer);
                }
                else
                {
                    api.vkCmdBeginRenderingKHR(context.CommandBuffer, &rendering);
                    api.vkCmdEndRenderingKHR(context.CommandBuffer);
                }
            }
        }), FrameGraph.Backbuffer);

        var capture = renderer.CaptureFrameAsync();
        renderer.Submit(frame.Record());
        var image = await capture.ConfigureAwait(false);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(image.Pixels[0]).IsEqualTo((byte)255);
        await Assert.That(image.Pixels[2]).IsEqualTo((byte)0);

        frame.Graph.AddRasterPass("after overlay", RenderPassEvent.Overlay, 1)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, clear: new ColorRgba(0, 1, 0, 1))
            .Record(frame, static (ClearFrame _, ref PassRecording _, int _) => { });
        renderer.Submit(frame.Record());
        var pixels = renderer.ReadbackColor(out _, out _);
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(pixels[1]).IsEqualTo((byte)255);
        if (renderer.SupportsPassTiming)
        {
            var timings = renderer.ReadPassTimings();
            await Assert.That(timings.Length).IsEqualTo(3);
            await Assert.That(timings[1]).IsEqualTo(0d);
            await Assert.That(timings[0]).IsGreaterThanOrEqualTo(0d);
        }
    }
}
