namespace Paradise.Ui.Noesis;

/// <summary>Records Noesis offscreen and overlay passes on the render thread.</summary>
/// <remarks>Initialization waits for the simulation thread to publish the view. Hosts supply the
/// native WebGPU device and format; LoadOp.Load composites the UI over the scene. What it creates keeps the device:
/// dispose it on the render thread before the renderer, or the device stays for the life of the process.</remarks>
public sealed class NoesisOverlayRenderer(
    NoesisViewCore core,
    Paradise.WebGPU.Device device,
    Paradise.WebGPU.TextureFormat colorFormat) : IDisposable
{
    private NoesisRenderDevice? _device;
    private bool _disposed;

    /// <summary>The render device, once the first frame after view publication has created
    /// it; null until then. Exposed for diagnostics (e.g. <see cref="NoesisRenderDevice.Unsupported"/>).</summary>
    public NoesisRenderDevice? Device => _device;

    /// <summary>Record the UI passes into the frame (render thread). No-op while the sim
    /// thread has not created the view yet.</summary>
    public void RecordOverlay(Paradise.WebGPU.CommandEncoder encoder, Paradise.WebGPU.TextureView backbuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var view = core.View;
        if (view is null) return; // sim thread has not created the UI yet — skip this frame

        if (_device is null)
        {
            // Deliberately outside the core's sync lock: Noesis's threading contract runs
            // Renderer.Init on the render thread while the View lives on the UI thread — Init
            // touches only render-side state, so it may overlap a concurrent sim-thread
            // View.Update. Only UpdateRenderTree synchronizes the two trees.
            _device = new NoesisRenderDevice(device, colorFormat);
            view.Renderer.Init(_device);
            _device.PrewarmPipelines();
        }

        // Always redraw into a fresh swapchain target. The unchanged flag can skip rendering only
        // when the target preserves the previous UI image.
        if (!core.TryUpdateRenderTree()) return;
        _device.BeginFrame(encoder, backbuffer, core.Width, core.Height);
        view.Renderer.RenderOffscreen();
        view.Renderer.Render();
        _device.EndFrame();
    }

    /// <summary>Shuts the view's renderer down and releases the render device, on the render thread.</summary>
    /// <remarks>The view stays the core's; it cannot be drawn again.</remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_device is null) return;
        core.View?.Renderer.Shutdown();
        _device.Dispose();
    }
}
