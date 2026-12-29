using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Paradise.WebGPU;

namespace Paradise.Ui.Noesis;

/// <summary>Implements Noesis paint, effects, stencil masking and dynamic buffers on
/// WebGPU.</summary>
/// <remarks>Frame order: BeginFrame, RenderOffscreen, Render, EndFrame. Custom effects are skipped
/// and recorded in Unsupported; dual-source blending uses SrcOver, offscreen MSAA uses 1x, and LCD text uses
/// ordinary SDF with SubpixelRendering disabled. It keeps a reference to the WebGPU device until it is disposed.</remarks>
public sealed class NoesisRenderDevice : global::Noesis.RenderDevice, IDisposable
{
    private const uint VertexBufferBytes = 8 * 1024 * 1024;
    private const uint IndexBufferBytes = 2 * 1024 * 1024;
    private const uint UniformRingBytes = 1024 * 1024;
    private const uint UniformAlign = 256;
    private const Paradise.WebGPU.TextureFormat StencilFormat = Paradise.WebGPU.TextureFormat.Stencil8;

    public readonly HashSet<string> Unsupported = new();

    /// <summary>Counts mapped blocks needing four-byte upload padding in the current
    /// frame.</summary>
    /// <remarks>Reset by BeginFrame; regression tests use the count to ensure the unaligned
    /// geometry case is exercised.</remarks>
    public int UnalignedMaps => _unalignedMaps;

    private readonly Device _device;
    private readonly Queue _queue;
    private readonly Paradise.WebGPU.TextureFormat _colorFormat;

    // Sub-allocated per frame; grown (never wrapped) when a frame's cumulative demand exceeds
    // capacity — wrapping would silently overwrite uniform/vertex/index data that earlier
    // batches in this same not-yet-submitted frame are still bound to.
    private Paradise.WebGPU.Buffer _vertexBuffer;
    private Paradise.WebGPU.Buffer _indexBuffer;
    private Paradise.WebGPU.Buffer _uniformBuffer;
    private uint _vertexCapacity = VertexBufferBytes;
    private uint _indexCapacity = IndexBufferBytes;
    private uint _uniformCapacity = UniformRingBytes;
    private readonly byte[] _vertexScratch = new byte[VertexBufferBytes];
    private readonly byte[] _indexScratch = new byte[IndexBufferBytes];
    private GCHandle _vertexPin;
    private GCHandle _indexPin;
    private uint _mappedVertexBytes;
    private uint _mappedIndexBytes;
    private uint _vertexCursor;
    private uint _indexCursor;
    private uint _vertexBase;
    private uint _indexBase;
    private uint _uniformCursor;
    private readonly byte[] _uniformScratch = new byte[512];
    private int _unalignedMaps;

    private readonly BindGroupLayout _bindGroupLayout;
    private readonly PipelineLayout _pipelineLayout;
    private readonly Dictionary<PipelineKey, RenderPipeline> _pipelines = new();
    private readonly Dictionary<BindKey, BindGroup> _bindGroups = new();
    private readonly Sampler[] _samplers = new Sampler[64];
    private readonly NativeImages _images = new();
    private readonly ConcurrentQueue<int> _retiredTextureIds = new();
    private bool _disposed;
    private readonly NoesisTexture _dummyRgba;
    private readonly NoesisTexture _dummyR8;

    private CommandEncoder? _encoder;
    private RenderPassEncoder? _pass;
    private TextureView? _onscreenColor;
    private NativeImage? _onscreenStencil;
    private uint _targetWidth;
    private uint _targetHeight;
    private NoesisRenderTarget? _activeSurface;
    private byte _stencilRef = byte.MaxValue; // force first SetStencilReference

    private readonly record struct PipelineKey(int Shader, global::Noesis.BlendMode Blend, global::Noesis.StencilMode Stencil, bool ColorEnable);
    private readonly record struct BindKey(int Pattern, int Ramps, int Image, int Glyphs, int Shadow, byte Sampler)
    {
        public bool Holds(HashSet<int> textures) => textures.Contains(Pattern) || textures.Contains(Ramps)
            || textures.Contains(Image) || textures.Contains(Glyphs) || textures.Contains(Shadow);
    }

    private sealed class NoesisTexture : global::Noesis.Texture
    {
        private static int s_nextId;
        private readonly NoesisRenderDevice _owner;
        private readonly NativeImage _image;

        public NoesisTexture(NoesisRenderDevice owner, NativeImage image, uint width, uint height, global::Noesis.TextureFormat format, bool hasMips)
        {
            _owner = owner; _image = image; W = width; H = height; Format = format; Mips = hasMips;
            Id = ++s_nextId;
        }

        // Noesis dropped its last reference.
        ~NoesisTexture()
        {
            _owner._retiredTextureIds.Enqueue(Id);
            _owner._images.Retire(_image);
        }

        public int Id { get; }
        public Paradise.WebGPU.Texture Native => _image.Texture;
        public TextureView View => _image.View;
        public uint W { get; }
        public uint H { get; }
        public global::Noesis.TextureFormat Format { get; }
        public bool Mips { get; }
        public override uint Width => W;
        public override uint Height => H;
        public override bool HasMipMaps => Mips;
        public override bool IsInverted => false;
        public override bool HasAlpha => Format != global::Noesis.TextureFormat.RGBX8;
    }

    private sealed class NoesisRenderTarget : global::Noesis.RenderTarget
    {
        public NoesisRenderTarget(NoesisTexture color, SharedStencil stencil)
        {
            Color = color; Stencil = stencil;
        }

        public NoesisTexture Color { get; }
        public SharedStencil Stencil { get; }
        public override global::Noesis.Texture Texture => Color;
    }

    /// <summary>The stencil a render target shares with its clones, retired once none of them is left.</summary>
    private sealed class SharedStencil(NativeImages owner, NativeImage image)
    {
        ~SharedStencil() => owner.Retire(image);

        public TextureView View => image.View;
    }

    public NoesisRenderDevice(Device device, Paradise.WebGPU.TextureFormat colorFormat)
    {
        if (device == default) throw new ArgumentException("The device is a null handle.", nameof(device));
        device.AddRef();
        _device = device;
        _queue = device.GetQueue();
        _colorFormat = colorFormat;

        _vertexBuffer = CreateBuffer("global::Noesis.VB", VertexBufferBytes, BufferUsage.Vertex | BufferUsage.CopyDst);
        _indexBuffer = CreateBuffer("global::Noesis.IB", IndexBufferBytes, BufferUsage.Index | BufferUsage.CopyDst);
        _uniformBuffer = CreateBuffer("global::Noesis.Uniforms", UniformRingBytes, BufferUsage.Uniform | BufferUsage.CopyDst);
        _vertexPin = GCHandle.Alloc(_vertexScratch, GCHandleType.Pinned);
        _indexPin = GCHandle.Alloc(_indexScratch, GCHandleType.Pinned);

        // Superset layout shared by every pipeline; unused bindings get dummy resources.
        _bindGroupLayout = _device.CreateBindGroupLayout(new BindGroupLayoutDescriptor
        {
            Label = "global::Noesis.BindGroupLayout"u8,
            Entries =
            [
                UniformEntry(0, ShaderStage.Vertex, 80),
                UniformEntry(1, ShaderStage.Fragment, 32),
                UniformEntry(2, ShaderStage.Fragment, 512),
                TextureEntry(3), TextureEntry(4), TextureEntry(5), TextureEntry(6), TextureEntry(7),
                new BindGroupLayoutEntry
                {
                    Binding = 8,
                    Visibility = ShaderStage.Fragment,
                    Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Filtering },
                },
            ],
        });
        _pipelineLayout = _device.CreatePipelineLayout(new PipelineLayoutDescriptor
        {
            BindGroupLayouts = [_bindGroupLayout],
        });

        _dummyRgba = CreateNativeTexture("global::Noesis.DummyRgba", 1, 1, 1, global::Noesis.TextureFormat.RGBA8);
        _dummyR8 = CreateNativeTexture("global::Noesis.DummyR8", 1, 1, 1, global::Noesis.TextureFormat.R8);

        static BindGroupLayoutEntry UniformEntry(uint binding, ShaderStage stage, ulong minSize) => new()
        {
            Binding = binding,
            Visibility = stage,
            Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform, HasDynamicOffset = true, MinBindingSize = minSize },
        };
        static BindGroupLayoutEntry TextureEntry(uint binding) => new()
        {
            Binding = binding,
            Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.Float, ViewDimension = TextureViewDimension._2D },
        };
    }

    private Paradise.WebGPU.Buffer CreateBuffer(string label, ulong size, BufferUsage usage) =>
        _device.CreateBuffer(new BufferDescriptor { Label = Encoding.UTF8.GetBytes(label), Size = size, Usage = usage });

    private NativeImage CreateStencil(string label, uint width, uint height) =>
        _images.Add(_device.CreateTexture(new TextureDescriptor
        {
            Label = Encoding.UTF8.GetBytes(label),
            Size = new Extent3D { Width = width, Height = height },
            Format = StencilFormat,
            Usage = TextureUsage.RenderAttachment,
            Dimension = TextureDimension._2D,
        }));

    /// <summary>Releases the textures Noesis dropped since the last frame, and the bind groups that hold them.</summary>
    private void ReleaseRetired()
    {
        if (!_retiredTextureIds.IsEmpty)
        {
            var retired = new HashSet<int>();
            while (_retiredTextureIds.TryDequeue(out var id)) retired.Add(id);
            foreach (var (key, bindGroup) in _bindGroups)
            {
                if (!key.Holds(retired)) continue;
                bindGroup.Dispose();
                _bindGroups.Remove(key);
            }
        }
        _images.ReleaseRetired();
    }

    private void ReleaseBindGroups()
    {
        foreach (var bindGroup in _bindGroups.Values) bindGroup.Dispose();
        _bindGroups.Clear();
    }

    // ---- frame protocol ----

    /// <summary>Attach the device to this frame's encoder and color target. The onscreen pass
    /// loads the existing contents (UI composites over the scene) and clears the device-owned
    /// stencil. Must be called before <c>view.Renderer.RenderOffscreen()</c>.</summary>
    public void BeginFrame(CommandEncoder encoder, TextureView colorTarget, uint width, uint height)
    {
        ReleaseRetired();
        _encoder = encoder;
        _onscreenColor = colorTarget;
        if (_onscreenStencil is null || _targetWidth != width || _targetHeight != height)
        {
            if (_onscreenStencil is { } outgrown)
            {
                _images.Retire(outgrown);
                _images.ReleaseRetired();
            }
            _onscreenStencil = CreateStencil("global::Noesis.OnscreenStencil", width, height);
        }
        _targetWidth = width;
        _targetHeight = height;
        _vertexCursor = 0;
        _indexCursor = 0;
        _uniformCursor = 0;
        _unalignedMaps = 0;
    }

    /// <summary>Detach from the frame encoder (the host submits it).</summary>
    public void EndFrame()
    {
        _encoder = null;
        _onscreenColor = null;
    }

    // ---- global::Noesis.RenderDevice ----

    public override global::Noesis.DeviceCaps Caps => new()
    {
        LinearRendering = false,
        SubpixelRendering = false,
        DepthRangeZeroToOne = true,
        ClipSpaceYInverted = false,
    };

    public override global::Noesis.RenderTarget CreateRenderTarget(string label, uint width, uint height, uint sampleCount, bool needsPingPong)
    {
        if (sampleCount > 1) Unsupported.Add($"MSAA x{sampleCount} (rendered 1x)");
        var color = CreateNativeTexture($"{label}.Color", width, height, 1, global::Noesis.TextureFormat.RGBA8, renderTarget: true);
        return new NoesisRenderTarget(color, new SharedStencil(_images, CreateStencil($"{label}.Stencil", width, height)));
    }

    public override global::Noesis.RenderTarget CloneRenderTarget(string label, global::Noesis.RenderTarget surface)
    {
        // Same size, fresh color, SHARED stencil (the reference devices share it too).
        var source = (NoesisRenderTarget)surface;
        var color = CreateNativeTexture($"{label}.Color", source.Color.W, source.Color.H, 1, global::Noesis.TextureFormat.RGBA8, renderTarget: true);
        return new NoesisRenderTarget(color, source.Stencil);
    }

    public override void SetRenderTarget(global::Noesis.RenderTarget surface)
    {
        EndActivePass();
        _activeSurface = (NoesisRenderTarget)surface;
        BeginPass("global::Noesis.Offscreen"u8, _activeSurface.Color.View, LoadOp.Clear, _activeSurface.Stencil.View);
    }

    private void BeginPass(ReadOnlySpan<byte> label, TextureView color, LoadOp load, TextureView stencil)
    {
        var attachment = new RenderPassColorAttachment { View = color, LoadOp = load, StoreOp = StoreOp.Store };
        _pass = _encoder!.Value.BeginRenderPass(new RenderPassDescriptor
        {
            Label = label,
            ColorAttachments = new ReadOnlySpan<RenderPassColorAttachment>(in attachment),
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = stencil,
                StencilLoadOp = LoadOp.Clear,
                StencilStoreOp = StoreOp.Discard,
            },
        });
        _stencilRef = byte.MaxValue;
    }

    public override void BeginTile(global::Noesis.RenderTarget surface, global::Noesis.Tile tile)
    {
        // Tile origin is bottom-left in Noesis; WebGPU scissor is top-left.
        var target = (NoesisRenderTarget)surface;
        var y = target.Color.H - (tile.Y + tile.Height);
        _pass!.Value.SetScissorRect(tile.X, y, tile.Width, tile.Height);
    }

    public override void EndTile(global::Noesis.RenderTarget surface)
        => _pass!.Value.SetScissorRect(0, 0, ((NoesisRenderTarget)surface).Color.W, ((NoesisRenderTarget)surface).Color.H);

    public override void ResolveRenderTarget(global::Noesis.RenderTarget surface, global::Noesis.Tile[] tiles) => EndActivePass();

    public override void BeginOffscreenRender() { }

    public override void EndOffscreenRender() => EndActivePass();

    public override void BeginOnscreenRender()
    {
        var target = _onscreenColor ?? throw new InvalidOperationException("BeginFrame was not called.");
        // Loaded: the UI composites over the scene.
        BeginPass("global::Noesis.Onscreen"u8, target, LoadOp.Load, _onscreenStencil!.View);
        _activeSurface = null;
    }

    public override void EndOnscreenRender() => EndActivePass();

    private void EndActivePass()
    {
        if (_pass is not { } pass) return;
        _pass = null;
        using (pass) pass.End();
    }

    // ---- textures ----

    public override global::Noesis.Texture CreateTexture(string label, uint width, uint height, uint numLevels, global::Noesis.TextureFormat format, IntPtr data)
    {
        var texture = CreateNativeTexture(label, width, height, numLevels, format);
        if (data != IntPtr.Zero)
        {
            // The native contract is `const void** data`: an array of numLevels pointers,
            // each to that level's tightly-packed pixels (SIGBUS-verified — it is NOT one
            // contiguous allocation).
            unsafe
            {
                var levels = (IntPtr*)data;
                var w = width;
                var h = height;
                for (var level = 0u; level < numLevels; level++)
                {
                    if (levels[level] != IntPtr.Zero)
                    {
                        UploadLevel(texture, level, 0, 0, w, h, levels[level]);
                    }
                    w = Math.Max(1, w / 2);
                    h = Math.Max(1, h / 2);
                }
            }
        }
        return texture;
    }

    public override void UpdateTexture(global::Noesis.Texture texture, uint level, uint x, uint y, uint width, uint height, IntPtr data)
        => UploadLevel((NoesisTexture)texture, level, x, y, width, height, data);

    private NoesisTexture CreateNativeTexture(string label, uint width, uint height, uint numLevels, global::Noesis.TextureFormat format, bool renderTarget = false)
    {
        var native = _device.CreateTexture(new TextureDescriptor
        {
            Label = Encoding.UTF8.GetBytes(label ?? string.Empty),
            Size = new Extent3D { Width = width, Height = height },
            // Render targets must match the shared pipeline color format. Sampled textures retain
            // Noesis's RGBA8/R8 upload formats.
            Format = renderTarget
                ? _colorFormat
                : format == global::Noesis.TextureFormat.R8 ? Paradise.WebGPU.TextureFormat.R8Unorm : Paradise.WebGPU.TextureFormat.RGBA8Unorm,
            Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst | (renderTarget ? TextureUsage.RenderAttachment : default),
            MipLevelCount = numLevels,
            Dimension = TextureDimension._2D,
        });
        return new NoesisTexture(this, _images.Add(native), width, height, format, numLevels > 1);
    }

    private unsafe void UploadLevel(NoesisTexture texture, uint level, uint x, uint y, uint width, uint height, IntPtr data)
    {
        var bpp = BytesPerPixel(texture.Format);
        var destination = new TexelCopyTextureInfo { Texture = texture.Native, MipLevel = level, Origin = new Origin3D { X = x, Y = y } };
        var layout = new TexelCopyBufferLayout { Offset = 0, BytesPerRow = width * bpp, RowsPerImage = height };
        var size = new Extent3D { Width = width, Height = height };
        _queue.WriteTexture(destination, new ReadOnlySpan<byte>((void*)data, (int)(width * height * bpp)), layout, size);
    }

    private static uint BytesPerPixel(global::Noesis.TextureFormat format) => format == global::Noesis.TextureFormat.R8 ? 1u : 4u;

    // ---- geometry ----

    public override IntPtr MapVertices(uint bytes)
    {
        _mappedVertexBytes = bytes;
        return _vertexPin.AddrOfPinnedObject();
    }

    public override void UnmapVertices()
    {
        // Sub-allocate: WriteBuffer stages immediately and applies in queue order, so distinct
        // regions per map keep every already-recorded draw pointing at stable data. Grow
        // (never wrap) when this frame's cumulative demand exceeds capacity — wrapping would
        // silently overwrite an earlier, still-unsubmitted batch's vertex data.
        _vertexBase = _vertexCursor;
        if (_mappedVertexBytes > 0)
        {
            var needed = Align4(_vertexBase + _mappedVertexBytes);
            if (needed > _vertexCapacity)
            {
                _vertexBuffer = GrowBuffer(_vertexBuffer, "global::Noesis.VB", BufferUsage.Vertex | BufferUsage.CopyDst, needed, ref _vertexCapacity);
                _vertexBase = 0;
            }
            WriteAligned(_vertexBuffer, _vertexBase, _vertexScratch, _mappedVertexBytes);
            _vertexCursor = Align4(_vertexBase + _mappedVertexBytes);
        }
        _mappedVertexBytes = 0;
    }

    public override IntPtr MapIndices(uint bytes)
    {
        _mappedIndexBytes = bytes;
        return _indexPin.AddrOfPinnedObject();
    }

    public override void UnmapIndices()
    {
        _indexBase = _indexCursor;
        if (_mappedIndexBytes > 0)
        {
            var needed = Align4(_indexBase + _mappedIndexBytes);
            if (needed > _indexCapacity)
            {
                _indexBuffer = GrowBuffer(_indexBuffer, "global::Noesis.IB", BufferUsage.Index | BufferUsage.CopyDst, needed, ref _indexCapacity);
                _indexBase = 0;
            }
            WriteAligned(_indexBuffer, _indexBase, _indexScratch, _mappedIndexBytes);
            _indexCursor = Align4(_indexBase + _mappedIndexBytes);
        }
        _mappedIndexBytes = 0;
    }

    private static uint Align4(uint v) => (v + 3u) & ~3u;

    /// <summary>Uploads a mapped block with its length rounded up to four bytes.</summary>
    /// <remarks>WriteBuffer rejects unaligned lengths, including odd counts of 16-bit indices.
    /// Cursors and scratch allocations are already aligned, so padding occupies unused bytes within
    /// bounds.</remarks>
    private void WriteAligned(Paradise.WebGPU.Buffer buffer, uint offset, byte[] scratch, uint bytes)
    {
        var padded = Align4(bytes);
        if (padded != bytes) _unalignedMaps++;
        if (padded > scratch.Length)
        {
            throw new InvalidOperationException(
                $"Noesis mapped {bytes} bytes, more than the {scratch.Length}-byte staging buffer.");
        }
        _queue.WriteBuffer<byte>(buffer, offset, scratch.AsSpan(0, (int)padded));
    }

    /// <summary>Allocate a fresh, larger buffer for the remainder of this (and future) frames.
    /// The old buffer is released but not destroyed — commands already recorded against it this frame are
    /// still unsubmitted and keep it until they have run.</summary>
    private Paradise.WebGPU.Buffer GrowBuffer(Paradise.WebGPU.Buffer outgrown, string label, BufferUsage usage, uint needed, ref uint capacity)
    {
        outgrown.Dispose();
        var next = capacity;
        while (next < needed) next *= 2;
        capacity = next;
        return CreateBuffer(label, next, usage);
    }

    // ---- draw ----

    public override void DrawBatch(ref global::Noesis.Batch batch)
    {
        if (_pass is null) throw new InvalidOperationException("DrawBatch outside a render pass.");
        var variant = NoesisShaderCatalog.Variants[batch.Shader.Index];
        if (variant.Effect == NoesisShaderCatalog.Effect.Custom)
        {
            Unsupported.Add("Custom_Effect");
            return;
        }

        var pipeline = GetPipeline(variant, batch.RenderState);
        var vsSlot = WriteUniform(batch.VertexUniform0, batch.VertexUniform1);
        var ps0Slot = WriteUniform(batch.PixelUniform0, default);
        var ps1Slot = WriteUniform(batch.PixelUniform1, default, 512);
        var bindGroup = GetBindGroup(variant, ref batch);

        var pass = _pass!.Value;
        pass.SetPipeline(pipeline);
        // Each slot is a dynamic byte offset into the uniform buffer; the bindings have base offset zero.
        ReadOnlySpan<uint> offsets = [vsSlot, ps0Slot, ps1Slot];
        pass.SetBindGroup(0, bindGroup, offsets);
        if (_stencilRef != batch.StencilRef)
        {
            pass.SetStencilReference(batch.StencilRef);
            _stencilRef = batch.StencilRef;
        }
        pass.SetVertexBuffer(0, _vertexBuffer, _vertexBase + batch.VertexOffset, _vertexCapacity - (_vertexBase + batch.VertexOffset));
        pass.SetIndexBuffer(_indexBuffer, Paradise.WebGPU.IndexFormat.Uint16, _indexBase, _indexCapacity - _indexBase);
        pass.DrawIndexed(batch.NumIndices, 1, batch.StartIndex, 0, 0);
    }

    private unsafe uint WriteUniform(in global::Noesis.UniformData first, in global::Noesis.UniformData second, uint slotBytes = 256)
    {
        var slot = Math.Max(slotBytes, UniformAlign);
        // Grow (never wrap) when this frame's cumulative demand exceeds capacity — wrapping to
        // offset 0 would silently overwrite an earlier, still-unsubmitted batch's uniform data,
        // since queue.WriteBuffer applies before the frame's single command buffer executes.
        if (_uniformCursor + slot > _uniformCapacity)
        {
            _uniformBuffer = GrowBuffer(_uniformBuffer, "global::Noesis.Uniforms", BufferUsage.Uniform | BufferUsage.CopyDst, _uniformCursor + slot, ref _uniformCapacity);
            _uniformCursor = 0;
            // Existing bind groups embed the old (now orphaned) buffer object; drop them so
            // every subsequent GetBindGroup call rebinds against the new one.
            ReleaseBindGroups();
        }
        var offset = _uniformCursor;
        _uniformCursor += slot;
        var scratch = _uniformScratch.AsSpan(0, (int)slotBytes);
        scratch.Clear();
        if (first.NumWords > 0 && first.Values != IntPtr.Zero)
        {
            new ReadOnlySpan<byte>((void*)first.Values, (int)Math.Min(first.NumWords * 4, slotBytes)).CopyTo(scratch);
        }
        if (second.NumWords > 0 && second.Values != IntPtr.Zero)
        {
            // Vertex cbuffer1 (SDF st1 scale) lands after the 64-byte projection.
            new ReadOnlySpan<byte>((void*)second.Values, (int)Math.Min(second.NumWords * 4, slotBytes - 64)).CopyTo(scratch[64..]);
        }
        _queue.WriteBuffer<byte>(_uniformBuffer, offset, scratch);
        return offset;
    }

    private BindGroup GetBindGroup(in NoesisShaderCatalog.Variant variant, ref global::Noesis.Batch batch)
    {
        var pattern = (NoesisTexture?)batch.Pattern ?? _dummyRgba;
        var ramps = (NoesisTexture?)batch.Ramps ?? _dummyRgba;
        var image = (NoesisTexture?)batch.Image ?? _dummyRgba;
        var glyphs = (NoesisTexture?)batch.Glyphs ?? _dummyR8;
        var shadow = (NoesisTexture?)batch.Shadow ?? _dummyR8;
        // One sampler binding: prefer the sampler state of the variant's primary texture.
        global::Noesis.SamplerState samplerState = default;
        if (variant.Paint is NoesisShaderCatalog.Paint.Linear or NoesisShaderCatalog.Paint.Radial)
            samplerState = batch.RampsSampler;
        else if (variant.Paint >= NoesisShaderCatalog.Paint.Pattern)
            samplerState = batch.PatternSampler;
        else if (variant.Effect == NoesisShaderCatalog.Effect.Sdf)
            samplerState = batch.GlyphsSampler;
        else if (variant.Effect is NoesisShaderCatalog.Effect.Opacity or NoesisShaderCatalog.Effect.Shadow
                 or NoesisShaderCatalog.Effect.Blur or NoesisShaderCatalog.Effect.Upsample)
            samplerState = batch.ImageSampler;
        var samplerByte = SamplerStateByte(samplerState);

        // Dynamic offsets make uniform slots part of SetBindGroup, so the cache key is only
        // resources. All three uniform bindings alias the ring buffer at offset 0.
        var key = new BindKey(pattern.Id, ramps.Id, image.Id, glyphs.Id, shadow.Id, samplerByte);
        if (_bindGroups.TryGetValue(key, out var cached)) return cached;

        var bindGroup = _device.CreateBindGroup(new BindGroupDescriptor
        {
            Label = "global::Noesis.BindGroup"u8,
            Layout = _bindGroupLayout,
            Entries =
            [
                new BindGroupEntry { Binding = 0, Buffer = _uniformBuffer, Offset = 0, Size = 80 },
                new BindGroupEntry { Binding = 1, Buffer = _uniformBuffer, Offset = 0, Size = 32 },
                new BindGroupEntry { Binding = 2, Buffer = _uniformBuffer, Offset = 0, Size = 512 },
                new BindGroupEntry { Binding = 3, TextureView = pattern.View },
                new BindGroupEntry { Binding = 4, TextureView = ramps.View },
                new BindGroupEntry { Binding = 5, TextureView = image.View },
                new BindGroupEntry { Binding = 6, TextureView = glyphs.View },
                new BindGroupEntry { Binding = 7, TextureView = shadow.View },
                new BindGroupEntry { Binding = 8, Sampler = GetSampler(samplerByte) },
            ],
        });
        _bindGroups[key] = bindGroup;
        return bindGroup;
    }

    private static byte SamplerStateByte(in global::Noesis.SamplerState state)
        => (byte)((int)state.WrapMode | ((int)state.MinMagFilter << 3) | ((int)state.MipFilter << 4));

    private Sampler GetSampler(byte key)
    {
        if (_samplers[key] is var cached && cached != default) return cached;
        var wrap = (global::Noesis.WrapMode)(key & 0b111);
        var minMag = (global::Noesis.MinMagFilter)((key >> 3) & 1);
        var mip = (global::Noesis.MipFilter)((key >> 4) & 0b11);
        var (u, v) = wrap switch
        {
            global::Noesis.WrapMode.ClampToEdge or global::Noesis.WrapMode.ClampToZero => (AddressMode.ClampToEdge, AddressMode.ClampToEdge),
            global::Noesis.WrapMode.Repeat => (AddressMode.Repeat, AddressMode.Repeat),
            global::Noesis.WrapMode.MirrorU => (AddressMode.MirrorRepeat, AddressMode.Repeat),
            global::Noesis.WrapMode.MirrorV => (AddressMode.Repeat, AddressMode.MirrorRepeat),
            _ => (AddressMode.MirrorRepeat, AddressMode.MirrorRepeat),
        };
        var filter = minMag == global::Noesis.MinMagFilter.Linear ? FilterMode.Linear : FilterMode.Nearest;
        var sampler = _device.CreateSampler(new SamplerDescriptor
        {
            Label = "global::Noesis.Sampler"u8,
            AddressModeU = u,
            AddressModeV = v,
            AddressModeW = AddressMode.ClampToEdge,
            MinFilter = filter,
            MagFilter = filter,
            MipmapFilter = mip == global::Noesis.MipFilter.Linear
                ? MipmapFilterMode.Linear
                : MipmapFilterMode.Nearest,
        });
        _samplers[key] = sampler;
        return sampler;
    }

    // ---- pipelines ----

    /// <summary>Compiles supported shader variants for common render states before drawing.</summary>
    /// <remarks>Other blend/stencil combinations still compile on first use.</remarks>
    public int PrewarmPipelines()
    {
        var count = 0;
        foreach (var variant in NoesisShaderCatalog.Variants)
        {
            if (variant.Effect == NoesisShaderCatalog.Effect.Custom) continue;
            GetPipeline(variant, global::Noesis.BlendMode.SrcOver, global::Noesis.StencilMode.Disabled, colorEnable: true);
            GetPipeline(variant, global::Noesis.BlendMode.SrcOver, global::Noesis.StencilMode.Equal_Keep, colorEnable: true);
            count += 2;
        }
        // The stencil-writing states used by masking.
        var mask = NoesisShaderCatalog.Variants[1];
        var clear = NoesisShaderCatalog.Variants[2];
        GetPipeline(mask, global::Noesis.BlendMode.SrcOver, global::Noesis.StencilMode.Equal_Incr, colorEnable: false);
        GetPipeline(mask, global::Noesis.BlendMode.SrcOver, global::Noesis.StencilMode.Equal_Decr, colorEnable: false);
        GetPipeline(clear, global::Noesis.BlendMode.SrcOver, global::Noesis.StencilMode.Clear, colorEnable: false);
        return count + 3;
    }

    private RenderPipeline GetPipeline(in NoesisShaderCatalog.Variant variant, in global::Noesis.RenderState state)
    {
        var blend = state.BlendMode;
        if (blend == global::Noesis.BlendMode.SrcOver_Dual)
        {
            Unsupported.Add("SrcOver_Dual (fell back to SrcOver)");
            blend = global::Noesis.BlendMode.SrcOver;
        }
        return GetPipeline(variant, blend, state.StencilMode, state.ColorEnable);
    }

    private RenderPipeline GetPipeline(in NoesisShaderCatalog.Variant variant, global::Noesis.BlendMode blend, global::Noesis.StencilMode stencilMode, bool colorEnable)
    {
        var key = new PipelineKey(variant.Index, blend, stencilMode, colorEnable);
        if (_pipelines.TryGetValue(key, out var cached)) return cached;

        var wgsl = NoesisShaderCatalog.GenerateWgsl(variant);
        // The pipeline keeps it once it is created.
        using var module = _device.CreateShaderModule(new ShaderModuleDescriptor
        {
            Label = Encoding.UTF8.GetBytes(variant.Name),
            ShaderSourceWGSL = new ShaderSourceWGSL { Code = Encoding.UTF8.GetBytes(wgsl) },
        });

        // Interleaved attributes with SEQUENTIAL shader locations (must match GenerateWgsl).
        var attributes = new List<VertexAttribute>();
        var offset = 0u;
        var location = 0u;
        foreach (var (attr, size) in NoesisShaderCatalog.AttrSizes)
        {
            if ((variant.Attrs & attr) == 0) continue;
            attributes.Add(new VertexAttribute
            {
                Format = attr switch
                {
                    NoesisShaderCatalog.Attr.Pos or NoesisShaderCatalog.Attr.Tex0 or NoesisShaderCatalog.Attr.Tex1 => VertexFormat.Float32x2,
                    NoesisShaderCatalog.Attr.Color => VertexFormat.Unorm8x4,
                    NoesisShaderCatalog.Attr.Coverage => VertexFormat.Float32,
                    NoesisShaderCatalog.Attr.Rect => VertexFormat.Unorm16x4,
                    _ => VertexFormat.Float32x4,
                },
                Offset = offset,
                ShaderLocation = location++,
            });
            offset += (uint)size;
        }
        var vertexLayout = new VertexBufferLayout
        {
            ArrayStride = (ulong)variant.Stride,
            StepMode = VertexStepMode.Vertex,
            Attributes = attributes.ToArray(),
        };

        var colorTarget = new ColorTargetState
        {
            Format = _colorFormat,
            Blend = BlendFor(blend),
            WriteMask = colorEnable ? ColorWriteMask.All : ColorWriteMask.None,
        };
        var (compare, passOp, writeMask) = stencilMode switch
        {
            global::Noesis.StencilMode.Equal_Keep or global::Noesis.StencilMode.Equal_Keep_ZTest => (CompareFunction.Equal, StencilOperation.Keep, 0u),
            global::Noesis.StencilMode.Equal_Incr => (CompareFunction.Equal, StencilOperation.IncrementClamp, 0xFFu),
            global::Noesis.StencilMode.Equal_Decr => (CompareFunction.Equal, StencilOperation.DecrementClamp, 0xFFu),
            global::Noesis.StencilMode.Clear => (CompareFunction.Always, StencilOperation.Zero, 0xFFu),
            _ => (CompareFunction.Always, StencilOperation.Keep, 0u), // Disabled(+ZTest)
        };

        var pipeline = _device.CreateRenderPipeline(new RenderPipelineDescriptor
        {
            Label = Encoding.UTF8.GetBytes(variant.Name),
            Layout = _pipelineLayout,
            Vertex = new VertexState
            {
                Module = module,
                EntryPoint = "vs_main"u8,
                Buffers = [vertexLayout],
            },
            Fragment = new FragmentState
            {
                Module = module,
                EntryPoint = "fs_main"u8,
                Targets = [colorTarget],
            },
            Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList },
            DepthStencil = new DepthStencilState
            {
                Format = StencilFormat,
                DepthWriteEnabled = OptionalBool.False,
                DepthCompare = CompareFunction.Undefined,
                StencilFront = new StencilFaceState { Compare = compare, FailOp = StencilOperation.Keep, DepthFailOp = StencilOperation.Keep, PassOp = passOp },
                StencilBack = new StencilFaceState { Compare = compare, FailOp = StencilOperation.Keep, DepthFailOp = StencilOperation.Keep, PassOp = passOp },
                StencilReadMask = 0xFF,
                StencilWriteMask = writeMask,
            },
        });
        _pipelines[key] = pipeline;
        return pipeline;
    }

    private static BlendState? BlendFor(global::Noesis.BlendMode mode) => mode switch
    {
        global::Noesis.BlendMode.Src => null, // replace
        global::Noesis.BlendMode.SrcOver_Multiply => Blend(BlendFactor.Dst, BlendFactor.OneMinusSrcAlpha),
        global::Noesis.BlendMode.SrcOver_Screen => Blend(BlendFactor.One, BlendFactor.OneMinusSrc),
        global::Noesis.BlendMode.SrcOver_Additive => Blend(BlendFactor.One, BlendFactor.One),
        _ => Blend(BlendFactor.One, BlendFactor.OneMinusSrcAlpha), // SrcOver (premultiplied)
    };

    private static BlendState Blend(BlendFactor src, BlendFactor dst) => new()
    {
        Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = src, DstFactor = dst },
        Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha },
    };

    /// <summary>Releases every native object and the pinned map buffers, then disposes the Noesis base component.</summary>
    /// <remarks>On the render thread, after the view's renderer was shut down. BaseComponent.Dispose is non-virtual;
    /// dispose through NoesisRenderDevice or IDisposable. Disposing through a base-typed reference skips this method and
    /// leaks the pinned arrays and the WebGPU device.</remarks>
    public new void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseBindGroups();
        _images.ReleaseAll();
        _onscreenStencil = null;
        foreach (var pipeline in _pipelines.Values) pipeline.Dispose();
        _pipelines.Clear();
        foreach (var sampler in _samplers) sampler.Dispose();
        Array.Clear(_samplers);
        _pipelineLayout.Dispose();
        _bindGroupLayout.Dispose();
        foreach (var buffer in (ReadOnlySpan<Paradise.WebGPU.Buffer>)[_vertexBuffer, _indexBuffer, _uniformBuffer])
        {
            buffer.Destroy();
            buffer.Dispose();
        }
        _queue.Dispose();
        _device.Dispose();
        if (_vertexPin.IsAllocated) _vertexPin.Free();
        if (_indexPin.IsAllocated) _indexPin.Free();
        base.Dispose();
    }
}
