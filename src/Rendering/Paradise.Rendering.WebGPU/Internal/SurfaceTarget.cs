using System;
using WgSurfaceGetCurrentTextureStatus = Paradise.WebGPU.SurfaceGetCurrentTextureStatus;
using WgTexture = Paradise.WebGPU.Texture;
using WgTextureView = Paradise.WebGPU.TextureView;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Borrows a window's current swapchain texture until presentation.</summary>
/// <remarks>Readable is null because the texture does not outlive its frame; mid-frame capture
/// requires a copyable surface configuration. The texture and its view are released at
/// <see cref="Present"/>.</remarks>
internal sealed class SurfaceTarget(SurfaceState surface) : IPresentationTarget
{
    private WgTexture _texture;
    private WgTextureView _view;

    public TextureFormat ColorFormat => FormatConversions.FromWgpu(surface.Format);

    public uint Width => surface.Width;

    public uint Height => surface.Height;

    public WgTexture? Readable => null;

    /// <summary>The texture acquired for this frame, dropped again at <see cref="Present"/> so a
    /// stale one can never be handed out — the surface will have rotated it back into the chain.</summary>
    public WgTexture? CurrentTexture => _texture == default ? null : _texture;

    public bool SupportsCapture => surface.CanCopyFrom;

    /// <summary>Always: a full swapchain blocks acquisition until the compositor returns a texture.</summary>
    public bool PacesFrames => true;

    public void Resize(uint width, uint height) => surface.Resize(width, height);

    public bool TryAcquireView(out WgTextureView view)
    {
        // A frame whose submission threw never reached Present.
        ReleaseFrame();
        // The caller owns a reference to the acquired texture and to the view it creates.
        var current = surface.Native.GetCurrentTexture();
        switch (current.Status)
        {
            case WgSurfaceGetCurrentTextureStatus.SuccessOptimal:
            case WgSurfaceGetCurrentTextureStatus.SuccessSuboptimal:
                break;
            case WgSurfaceGetCurrentTextureStatus.Outdated:
            case WgSurfaceGetCurrentTextureStatus.Lost:
                // Rebuild and skip: the swapchain itself is stale, so there is no texture to draw
                // into this frame. The next one gets a fresh chain.
                current.Texture.Dispose();
                surface.Reconfigure();
                view = default;
                return false;
            default:
                current.Texture.Dispose();
                throw new InvalidOperationException($"Surface texture acquisition failed: {current.Status}");
        }

        if (current.Texture == default)
            throw new InvalidOperationException(
                $"Surface texture was null despite status {current.Status} — WebGPU invariant violation.");
        _texture = current.Texture;
        _view = _texture.CreateView();
        view = _view;
        return true;
    }

    public void Present()
    {
        using (AutoreleasePool.Begin()) surface.Native.Present();
        // The texture belongs to the compositor again from here.
        ReleaseFrame();
    }

    public void Dispose()
    {
        ReleaseFrame();
        surface.Dispose();
    }

    private void ReleaseFrame()
    {
        _view.Dispose();
        _texture.Dispose();
        _view = default;
        _texture = default;
    }
}
