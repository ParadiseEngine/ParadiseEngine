using System;
using WebGpuSharp.Marshalling;
using WgTextureViewHandle = WebGpuSharp.FFI.TextureViewHandle;
using WgExtent3D = WebGpuSharp.Extent3D;
using WgTexture = WebGpuSharp.Texture;
using WgTextureDescriptor = WebGpuSharp.TextureDescriptor;
using WgTextureDimension = WebGpuSharp.TextureDimension;
using WgTextureFormat = WebGpuSharp.TextureFormat;
using WgTextureUsage = WebGpuSharp.TextureUsage;
using WgTextureView = WebGpuSharp.TextureView;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Owns a persistent offscreen target for rendering without a display.</summary>
/// <remarks>CopySrc permits readback after a frame; the texture remains valid until resize or
/// disposal. Its one view is a raw handle released with the texture, since WebGPUSharp's wrapper
/// can only be freed by a finalizer; a wrapper is made only for a host pass that asks.</remarks>
internal sealed class OffscreenTarget : IPresentationTarget
{
    private readonly WebGpuDevice _device;
    private WgTexture _texture;
    private WgTextureViewHandle _view;
    private WgTextureView? _viewWrapper;
    private bool _disposed;

    public OffscreenTarget(WebGpuDevice device, uint width, uint height)
    {
        _device = device;
        Width = width == 0 ? 1 : width;
        Height = height == 0 ? 1 : height;
        _texture = Create(device, Width, Height);
        _view = WebGPUMarshal.GetHandle(_texture).CreateView();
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

        ReleaseView();
        _texture.Destroy();
        Width = width;
        Height = height;
        _texture = Create(_device, width, height);
        _view = WebGPUMarshal.GetHandle(_texture).CreateView();
    }

    /// <summary>The persistent texture's one view, made with the texture.</summary>
    public bool TryAcquireView(out WgTextureViewHandle view)
    {
        view = _view;
        return true;
    }

    /// <remarks>The wrapper takes its own reference, released by its finalizer.</remarks>
    public WgTextureView CurrentView => _viewWrapper ??= _view.ToSafeHandle()!;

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
        ReleaseView();
        _texture.Destroy();
    }

    private void ReleaseView()
    {
        _view.Dispose();
        _view = default;
        _viewWrapper = null;
    }

    private static WgTexture Create(WebGpuDevice device, uint width, uint height)
    {
        var desc = new WgTextureDescriptor
        {
            Label = "ParadiseHeadlessTarget",
            Size = new WgExtent3D(width, height, 1),
            MipLevelCount = 1,
            SampleCount = 1,
            Dimension = WgTextureDimension.D2,
            Format = WgTextureFormat.BGRA8Unorm,
            // CopySrc is the whole point: without it the finished frame cannot be copied out.
            Usage = WgTextureUsage.RenderAttachment | WgTextureUsage.CopySrc,
        };
        var texture = device.Device.CreateTexture(in desc);
        device.References.Hold(texture);
        return texture;
    }
}
