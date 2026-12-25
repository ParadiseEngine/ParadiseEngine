using Paradise.Windowing;
using Paradise.Rendering.Graph;
using TUnit.Core;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>Smoke tests that exercise the headless adapter path. These hit live Dawn natives via
/// WebGPUSharp; if WebGPU is not exercisable on this host the tests skip cleanly via
/// <see cref="Skip.Test(string)"/> rather than failing. Two skip conditions:
/// <list type="bullet">
/// <item><see cref="AdapterUnavailableException"/> — Dawn loaded but returned no adapter (no
/// Vulkan/Metal/DX12 backend, e.g. CI without lavapipe + libvulkan1).</item>
/// <item><see cref="DllNotFoundException"/> — Dawn's <c>webgpu_dawn</c> native (or one of its
/// transitive dependencies, notably <c>libc++.so.1</c> on Linux) cannot be loaded by the runtime.
/// Equivalent "WebGPU not available on this host" condition.</item>
/// </list>
/// Device-creation or any other backend failure surfaces as a real test failure — only
/// host-environment unavailability is treated as "not applicable here".</summary>
public class HeadlessSmokeTests
{
    [Test]
    public async Task host_pass_executes_at_its_graph_position_and_is_included_in_capture()
    {
        using var renderer = TryCreateHeadlessOrSkip(16, 16);
        if (renderer is null) return;
        renderer.PassTimingEnabled = true;
        var frame = new ClearFrame(new ColorRgba(1, 0, 0, 1));
        var calls = 0;
        frame.Graph.AddHostPass("native", RenderPassEvent.Overlay, new WebGpuHostPass((encoder, target) =>
        {
            calls++;
            var descriptor = new WebGpuSharp.RenderPassDescriptor
            {
                ColorAttachments = new WebGpuSharp.RenderPassColorAttachment[]
                {
                    new()
                    {
                        View = target,
                        LoadOp = WebGpuSharp.LoadOp.Clear,
                        StoreOp = WebGpuSharp.StoreOp.Store,
                        ClearValue = new WebGpuSharp.Color(0, 0, 1, 1),
                        DepthSlice = null,
                    },
                },
            };
            var pass = encoder.BeginRenderPass(in descriptor);
            pass.End();
        }), FrameGraph.Backbuffer);
        var stream = frame.Record();
        await Assert.That(calls).IsEqualTo(0);
        var capture = renderer.CaptureFrameAsync();
        renderer.Submit(stream);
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
        await Assert.That(pixels[0]).IsEqualTo((byte)0);
        await Assert.That(pixels[1]).IsEqualTo((byte)255);
        if (renderer.SupportsPassTiming)
        {
            var timings = renderer.ReadPassTimings();
            await Assert.That(timings.Length).IsEqualTo(3);
            await Assert.That(timings[1]).IsEqualTo(0d);
        }
    }

    private static WebGpuRenderer? TryCreateHeadlessOrSkip(uint width, uint height)
    {
        try
        {
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(width, height));
        }
        catch (AdapterUnavailableException ex)
        {
            GpuRequirement.Skip($"No WebGPU adapter available on this host: {ex.Message}");
            return null;
        }
        catch (DllNotFoundException ex)
        {
            GpuRequirement.Skip($"WebGPU native library not loadable on this host: {ex.Message}");
            return null;
        }
    }

    /// <summary>The descriptor route's twin of <see cref="TryCreateHeadlessOrSkip"/>. Same two
    /// host-unavailability conditions, because it is the same constructor underneath.</summary>
    private static WebGpuRenderer? TryCreateOrSkip(in SurfaceDescriptor surface)
    {
        try
        {
            return GpuRequirement.Accept(new WebGpuRenderer(in surface));
        }
        catch (AdapterUnavailableException ex)
        {
            GpuRequirement.Skip($"No WebGPU adapter available on this host: {ex.Message}");
            return null;
        }
        catch (DllNotFoundException ex)
        {
            GpuRequirement.Skip($"WebGPU native library not loadable on this host: {ex.Message}");
            return null;
        }
    }

    [Test]
    public async Task headless_renderer_initializes_and_disposes()
    {
        var renderer = TryCreateHeadlessOrSkip(64, 64);
        if (renderer is null) return;

        try
        {
            await Assert.That(renderer).IsNotNull();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task headless_renderer_renders_clear_frames()
    {
        var renderer = TryCreateHeadlessOrSkip(32, 32);
        if (renderer is null) return;

        try
        {
            for (var i = 0; i < 3; i++)
                renderer.RenderClearFrame(ColorRgba.CornflowerBlue);
            await Assert.That(renderer).IsNotNull();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task headless_renderer_resize_resizes_offscreen_target()
    {
        var renderer = TryCreateHeadlessOrSkip(16, 16);
        if (renderer is null) return;

        try
        {
            renderer.Resize(128, 96);
            renderer.RenderClearFrame(ColorRgba.Black);
            await Assert.That(renderer).IsNotNull();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task readback_color_returns_tightly_packed_bgra_of_the_cleared_frame()
    {
        const uint w = 40, h = 24; // width*4 = 160 is NOT a multiple of 256 → exercises row unpadding
        var renderer = TryCreateHeadlessOrSkip(w, h);
        if (renderer is null) return;

        try
        {
            // Pure red so the BGRA channel order is unambiguous (B=0, G=0, R=255) with no rounding.
            renderer.RenderClearFrame(new ColorRgba(1f, 0f, 0f, 1f));
            var pixels = renderer.ReadbackColor(out var rw, out var rh);

            await Assert.That(rw).IsEqualTo(w);
            await Assert.That(rh).IsEqualTo(h);
            // Tightly packed: exactly width*height*4 bytes, no row padding.
            await Assert.That(pixels.Length).IsEqualTo((int)(w * h * 4));

            // Center pixel, top-down row-major, BGRA byte order.
            var idx = (int)((h / 2) * w + (w / 2)) * 4;
            await Assert.That(pixels[idx + 0]).IsLessThan((byte)4);      // B
            await Assert.That(pixels[idx + 1]).IsLessThan((byte)4);      // G
            await Assert.That(pixels[idx + 2]).IsGreaterThan((byte)251); // R
            await Assert.That(pixels[idx + 3]).IsGreaterThan((byte)251); // A
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>A headless surface descriptor constructs a renderer with a persistent readable target.</summary>
    [Test]
    public async Task surface_ctor_builds_a_headless_renderer_from_a_headless_descriptor()
    {
        var desc = SurfaceDescriptor.Headless(64, 32);
        var renderer = TryCreateOrSkip(in desc);
        if (renderer is null) return;

        try
        {
            // The headless route exposes the expected format and supports synchronous ReadbackColor.
            await Assert.That(renderer.ColorFormat).IsEqualTo(TextureFormat.Bgra8Unorm);
            renderer.RenderClearFrame(new ColorRgba(0f, 0f, 0f, 1f));
            var pixels = renderer.ReadbackColor(out var width, out var height);
            await Assert.That(width).IsEqualTo(64u);
            await Assert.That(height).IsEqualTo(32u);
            await Assert.That(pixels.Length).IsEqualTo(64 * 32 * 4);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>A capture is the frame the renderer actually drew, delivered through a task the
    /// caller may await from anywhere. Headless here because that is what a test host can build,
    /// but the path is the shared one: the copy rides the frame's own command buffer.</summary>
    [Test]
    public async Task capture_frame_async_returns_the_frame_that_was_drawn()
    {
        var renderer = TryCreateHeadlessOrSkip(16, 8);
        if (renderer is null) return;

        try
        {
            await Assert.That(renderer.CanCaptureFrame).IsTrue();

            // Requested BEFORE the frame: the request queues and the next frame services it, which
            // is the whole shape of the API — a caller never has to know where the loop is.
            var pending = renderer.CaptureFrameAsync();
            renderer.RenderClearFrame(new ColorRgba(0f, 0f, 1f, 1f));
            var image = await pending.ConfigureAwait(false);

            await Assert.That(image.Width).IsEqualTo(16u);
            await Assert.That(image.Height).IsEqualTo(8u);
            await Assert.That(image.Pixels.Length).IsEqualTo(16 * 8 * 4);
            // BGRA: pure blue is B=255, R=0. Checks channel order as well as content.
            await Assert.That(image.Pixels[0]).IsEqualTo((byte)255);
            await Assert.That(image.Pixels[2]).IsEqualTo((byte)0);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>Two requests posted before a single frame are both served BY that frame, rather
    /// than one being dropped or made to wait for a second.</summary>
    [Test]
    public async Task several_requests_are_served_by_one_frame()
    {
        var renderer = TryCreateHeadlessOrSkip(8, 8);
        if (renderer is null) return;

        try
        {
            var first = renderer.CaptureFrameAsync();
            var second = renderer.CaptureFrameAsync();

            renderer.RenderClearFrame(new ColorRgba(0f, 1f, 0f, 1f));

            var a = await first.ConfigureAwait(false);
            var b = await second.ConfigureAwait(false);
            await Assert.That(a.Pixels.Length).IsEqualTo(b.Pixels.Length);
            await Assert.That(a.Pixels[1]).IsEqualTo((byte)255); // green
            await Assert.That(b.Pixels[1]).IsEqualTo((byte)255);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>A pacing stall throws after the frame's captures left the queue. Both presenting
    /// paths fail those captures with the stall rather than strand them, and the renderer keeps
    /// serving captures once the GPU catches up.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_pacing_stall_faults_the_frames_captures_instead_of_stranding_them(bool throughSubmit)
    {
        var renderer = TryCreateHeadlessOrSkip(8, 8);
        if (renderer is null) return;

        try
        {
            var stall = new TimeoutException("Injected pacing stall.");
            var stalled = true;
            renderer.FramePacer = new Internal.FramePacer(targetPacesFrames: false, framesInFlight: 1, _ =>
            {
                if (stalled) throw stall;
            });
            var clear = new ClearFrame(new ColorRgba(0f, 1f, 0f, 1f));
            void Present()
            {
                if (throughSubmit) renderer.Submit(clear.Record());
                else renderer.RenderClearFrame(new ColorRgba(0f, 1f, 0f, 1f));
            }

            Present(); // First frame: nothing in flight, so no wait.
            var first = renderer.CaptureFrameAsync();
            var second = renderer.CaptureFrameAsync();

            var thrown = await Assert.That(Present).Throws<TimeoutException>();
            await Assert.That(ReferenceEquals(thrown, stall)).IsTrue();
            await Assert.That(first.IsFaulted && second.IsFaulted).IsTrue();
            await Assert.That(ReferenceEquals(first.Exception!.InnerException, stall)).IsTrue();
            await Assert.That(ReferenceEquals(second.Exception!.InnerException, stall)).IsTrue();

            stalled = false;
            var recovered = renderer.CaptureFrameAsync();
            Present();
            var image = await recovered.ConfigureAwait(false);
            await Assert.That(image.Pixels[1]).IsEqualTo((byte)255); // green
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>A request with nothing rendering behind it stays pending — it is not silently
    /// completed with a stale or empty image, which would be the dangerous answer.</summary>
    [Test]
    public async Task a_request_waits_for_a_frame()
    {
        var renderer = TryCreateHeadlessOrSkip(8, 8);
        if (renderer is null) return;

        try
        {
            var pending = renderer.CaptureFrameAsync();

            var finished = await Task.WhenAny(pending, Task.Delay(250)).ConfigureAwait(false);
            await Assert.That(finished).IsNotEqualTo((Task)pending);
            await Assert.That(pending.IsCompleted).IsFalse();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>Disposal faults queued capture requests that no future frame can serve.</summary>
    [Test]
    public async Task disposal_faults_a_request_no_frame_will_serve()
    {
        var renderer = TryCreateHeadlessOrSkip(8, 8);
        if (renderer is null) return;

        var pending = renderer.CaptureFrameAsync();
        renderer.Dispose();

        await Assert.That(async () => await pending.ConfigureAwait(false))
            .Throws<ObjectDisposedException>();
    }

    /// <summary>
    /// A request racing disposal is never left pending.
    ///
    /// The hazard is a torn check-then-enqueue: a caller passes the disposed guard, Dispose runs to
    /// completion on another thread (setting the flag and draining what it can see), and the caller
    /// then enqueues into a queue nothing will ever look at again. That task would hang for the
    /// life of the process — the same "my await never returns" failure this capture path exists to
    /// prevent, reintroduced for the concurrent case the API advertises.
    ///
    /// Every handed-out task must SETTLE: faulted by the drain if it got in, while the call itself
    /// may legally throw if it did not. What must never happen is a task that does neither.
    ///
    /// <b>This does not reproduce the race, and is not what guards it.</b> Run against the
    /// unguarded build it passed three times out of three — the window is a few instructions wide
    /// and disposal has to both flag and drain inside it. What it pins is the post-condition
    /// through the REAL renderer, end to end.
    ///
    /// The race itself is guarded by <c>Paradise.Rendering.WebGPU.CoyoteTest</c>, which schedules
    /// the interleavings rather than hoping for one: against the same broken code it fails in
    /// under 200 iterations with "a request the queue accepted was left pending after close".
    /// </summary>
    [Test]
    public async Task a_request_racing_disposal_never_hangs()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var renderer = TryCreateHeadlessOrSkip(8, 8);
            if (renderer is null) return;

            using var start = new ManualResetEventSlim();
            var poster = Task.Run(() =>
            {
                var handed = new List<Task<ColorReadback>>();
                start.Wait();
                for (var i = 0; i < 64; i++)
                {
                    try
                    {
                        handed.Add(renderer.CaptureFrameAsync());
                    }
                    catch (ObjectDisposedException)
                    {
                        break; // the legal outcome for a call that lost the race
                    }
                }
                return handed;
            });

            start.Set();
            renderer.Dispose();
            var requested = await poster.ConfigureAwait(false);

            foreach (var task in requested)
            {
                var settled = await Task.WhenAny(task, Task.Delay(2000)).ConfigureAwait(false);
                await Assert.That(ReferenceEquals(settled, task)).IsTrue();
            }
        }
    }

    /// <summary>Asking a disposed renderer is a refusal, not a task that quietly never
    /// completes.</summary>
    [Test]
    public async Task capturing_after_disposal_throws()
    {
        var renderer = TryCreateHeadlessOrSkip(8, 8);
        if (renderer is null) return;

        renderer.Dispose();

        await Assert.That(() => renderer.CaptureFrameAsync()).Throws<ObjectDisposedException>();
    }

    /// <summary>The clear-frame path serves captures too. It presents a frame, so it owes the
    /// queue one — the bug this pins was a request queued against a renderer driven only through
    /// RenderClearFrame, which waited on a frame that never looked.</summary>
    [Test]
    public async Task the_clear_frame_path_serves_captures_as_well()
    {
        var renderer = TryCreateHeadlessOrSkip(8, 8);
        if (renderer is null) return;

        try
        {
            var pending = renderer.CaptureFrameAsync();

            renderer.RenderClearFrame(new ColorRgba(1f, 0f, 0f, 1f));

            var image = await pending.ConfigureAwait(false);
            await Assert.That(image.Pixels[2]).IsEqualTo((byte)255); // BGRA: red
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>The named factory still works and still means the same thing — it is the same
    /// constructor underneath now, which is exactly what must not regress.</summary>
    [Test]
    public async Task create_headless_agrees_with_the_descriptor_route()
    {
        var named = TryCreateHeadlessOrSkip(48, 24);
        if (named is null) return;
        var desc = SurfaceDescriptor.Headless(48, 24);
        var described = TryCreateOrSkip(in desc);
        if (described is null)
        {
            named.Dispose();
            return;
        }

        try
        {
            await Assert.That(named.ColorFormat).IsEqualTo(described.ColorFormat);
            named.RenderClearFrame(new ColorRgba(0f, 0f, 0f, 1f));
            described.RenderClearFrame(new ColorRgba(0f, 0f, 0f, 1f));
            var a = named.ReadbackColor(out var aw, out var ah);
            var b = described.ReadbackColor(out var bw, out var bh);
            await Assert.That(aw).IsEqualTo(bw);
            await Assert.That(ah).IsEqualTo(bh);
            await Assert.That(a.Length).IsEqualTo(b.Length);
        }
        finally
        {
            described.Dispose();
            named.Dispose();
        }
    }
}
