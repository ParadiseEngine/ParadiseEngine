using System;
using WgDevice = Paradise.WebGPU.Device;
using WgExtent3D = Paradise.WebGPU.Extent3D;
using WgTexture = Paradise.WebGPU.Texture;
using WgTextureDescriptor = Paradise.WebGPU.TextureDescriptor;
using WgTextureDimension = Paradise.WebGPU.TextureDimension;
using WgTextureFormat = Paradise.WebGPU.TextureFormat;
using WgTextureUsage = Paradise.WebGPU.TextureUsage;
using WgTextureView = Paradise.WebGPU.TextureView;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Owns a persistent offscreen target for rendering without a display.</summary>
/// <remarks>CopySrc permits readback after a frame; the texture and its one view remain valid until
/// resize or disposal.</remarks>
internal sealed class OffscreenTarget : IPresentationTarget
{
    private readonly WgDevice _device;
    private WgTexture _texture;
    private WgTextureView _view;
    private bool _disposed;

    public OffscreenTarget(WebGpuDevice device, uint width, uint height)
    {
        _device = device.Device;
        Create(width == 0 ? 1 : width, height == 0 ? 1 : height);
    }

    public TextureFormat ColorFormat => TextureFormat.Bgra8Unorm;

    public uint Width { get; private set; }

    public uint Height { get; private set; }

    public WgTexture? Readable => _texture;

    /// <summary>The same texture every frame — it is ours, so "current" and "readable" coincide.</summary>
    public WgTexture? CurrentTexture => _texture;

    /// <summary>Always: <see cref="Create"/> asks for <c>CopySrc</c> unconditionally.</summary>
    public bool SupportsCapture => true;

    /// <summary>Never: nothing here waits for the GPU, which is why the renderer paces this target.</summary>
    public bool PacesFrames => false;

    public void Resize(uint width, uint height)
    {
        if (width == 0) width = 1;
        if (height == 0) height = 1;
        if (width == Width && height == Height)
        {
            return;
        }

        Release();
        Create(width, height);
    }

    /// <summary>The persistent texture's one view, made with the texture.</summary>
    public bool TryAcquireView(out WgTextureView view)
    {
        view = _view;
        return true;
    }

    /// <summary>Nothing to present to. The frame is finished and simply stays in the texture,
    /// which is where <c>ReadbackColor</c> finds it.</summary>
    public void Present()
    {
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Release();
    }

    private void Release()
    {
        _view.Dispose();
        _texture.Destroy();
        _texture.Dispose();
        _view = default;
        _texture = default;
    }

    private void Create(uint width, uint height)
    {
        Width = width;
        Height = height;
        _texture = _device.CreateTexture(new WgTextureDescriptor
        {
            Label = "ParadiseHeadlessTarget"u8,
            Size = new WgExtent3D { Width = width, Height = height },
            Dimension = WgTextureDimension._2D,
            Format = WgTextureFormat.BGRA8Unorm,
            // CopySrc is the whole point: without it the finished frame cannot be copied out.
            Usage = WgTextureUsage.RenderAttachment | WgTextureUsage.CopySrc,
        });
        _view = _texture.CreateView();
    }
}
