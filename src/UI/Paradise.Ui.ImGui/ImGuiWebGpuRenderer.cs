using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Paradise.WebGPU;

namespace Paradise.Ui.ImGui;

/// <summary>Renders ImGui snapshots as a WebGPU overlay on the render thread.</summary>
/// <remarks>Apply ordered texture operations before Render; host textures use RegisterTexture and a
/// separate ID range. The pipeline uses straight-alpha blending, orthographic projection,
/// per-command scissors and LoadOp.Load. It keeps a reference to the device until it is disposed, and what it creates
/// keeps the device too: dispose it on the render thread, or the device stays for the life of the process.</remarks>
public sealed class ImGuiWebGpuRenderer : IDisposable
{
    /// <summary>Where host-owned texture ids start. ImGui numbers its own textures from a
    /// counter that starts at 1 and increments once per texture ever created, so a host that
    /// registers above this bound cannot collide with it in any plausible session — while
    /// still leaving both spaces plain integers a draw command can carry.</summary>
    public const ulong FirstHostTextureId = 1UL << 32;

    /// <summary>Ages retired textures over three successful ApplyTextureOps calls, including retirement.</summary>
    /// <remarks>This is a fixed grace period, not snapshot reference tracking; older snapshots
    /// skip commands whose texture lookup has expired.</remarks>
    private const int DestroyDelayFrames = 3;

    private readonly Device _device;
    private readonly Queue _queue;
    private readonly RenderPipeline _pipeline;
    private readonly Paradise.WebGPU.Buffer _uniformBuffer;
    private readonly Sampler _sampler;
    private readonly BindGroupLayout _bindGroupLayout;
    private readonly Dictionary<ulong, BindGroup> _bindGroups = new();
    private readonly Dictionary<ulong, TextureView> _textures = new();
    /// <summary>Textures this renderer allocated itself (ImGui's), which it therefore has to
    /// free. Host textures in <see cref="_textures"/> are the host's to dispose.</summary>
    private readonly Dictionary<ulong, Texture> _ownedTextures = new();
    private readonly List<RetiredTexture> _retiring = new();
    private Paradise.WebGPU.Buffer _vertexBuffer;
    private Paradise.WebGPU.Buffer _indexBuffer;
    private ulong _vertexCapacity;
    private ulong _indexCapacity;
    private bool _disposed;

    public ImGuiWebGpuRenderer(Device device, TextureFormat colorFormat)
    {
        if (device == default) throw new ArgumentException("The device is a null handle.", nameof(device));
        device.AddRef();
        _device = device;
        _queue = device.GetQueue();

        _uniformBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Label = "ImGui.Uniforms"u8,
            Size = 64,
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
        });

        _sampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "ImGui.Sampler"u8,
            MinFilter = FilterMode.Linear,
            MagFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Nearest,
            AddressModeU = AddressMode.ClampToEdge,
            AddressModeV = AddressMode.ClampToEdge,
            AddressModeW = AddressMode.ClampToEdge,
        });

        _bindGroupLayout = device.CreateBindGroupLayout(new BindGroupLayoutDescriptor
        {
            Label = "ImGui.BindGroupLayout"u8,
            Entries =
            [
                new BindGroupLayoutEntry
                {
                    Binding = 0,
                    Visibility = ShaderStage.Vertex,
                    Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform, MinBindingSize = 64 },
                },
                new BindGroupLayoutEntry
                {
                    Binding = 1,
                    Visibility = ShaderStage.Fragment,
                    Texture = new TextureBindingLayout { SampleType = TextureSampleType.Float, ViewDimension = TextureViewDimension._2D },
                },
                new BindGroupLayoutEntry
                {
                    Binding = 2,
                    Visibility = ShaderStage.Fragment,
                    Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Filtering },
                },
            ],
        });
        // The pipeline keeps both once it is created.
        using var pipelineLayout = device.CreatePipelineLayout(new PipelineLayoutDescriptor
        {
            BindGroupLayouts = [_bindGroupLayout],
        });
        using var module = device.CreateShaderModule(new ShaderModuleDescriptor
        {
            Label = "ImGui"u8,
            ShaderSourceWGSL = new ShaderSourceWGSL { Code = Wgsl },
        });
        var vertexLayout = new VertexBufferLayout
        {
            ArrayStride = ImGuiDrawSnapshot.VertexStride,
            StepMode = VertexStepMode.Vertex,
            Attributes = new VertexAttribute[]
            {
                new() { Format = VertexFormat.Float32x2, Offset = 0, ShaderLocation = 0 },
                new() { Format = VertexFormat.Float32x2, Offset = 8, ShaderLocation = 1 },
                new() { Format = VertexFormat.Unorm8x4, Offset = 16, ShaderLocation = 2 },
            },
        };
        var colorTarget = new ColorTargetState
        {
            Format = colorFormat,
            // ImGui emits straight (non-premultiplied) alpha.
            Blend = new BlendState
            {
                Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.SrcAlpha, DstFactor = BlendFactor.OneMinusSrcAlpha },
                Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha },
            },
        };
        _pipeline = device.CreateRenderPipeline(new RenderPipelineDescriptor
        {
            Label = "ImGui"u8,
            Layout = pipelineLayout,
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
        });
    }

    /// <summary>Applies texture operations in order and clears the list once they have been
    /// applied.</summary>
    /// <remarks>Call once per render frame before Render. AcquireForRender appends so skipped
    /// frames retain work; do not coalesce the create/update/destroy sequence.</remarks>
    public void ApplyTextureOps(List<ImGuiTextureOp> ops)
    {
        ArgumentNullException.ThrowIfNull(ops);
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                case ImGuiTextureOpKind.Create:
                    CreateTexture(op);
                    break;
                case ImGuiTextureOpKind.Update:
                    UpdateTexture(op);
                    break;
                case ImGuiTextureOpKind.Destroy:
                    RetireTexture(op.TextureId);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(ops), op.Kind, "Unknown ImGui texture op.");
            }
        }
        // A failure leaves the list intact. Retrying replays earlier operations too: Create
        // replaces a live ID and repeated Destroy is a no-op; invalid operations still need correction.
        // Only a fully applied list hands its pixel arrays back to the capture's pool.
        ImGuiTextureOps.ReleaseApplied(ops);
        AgeRetiredTextures();
    }

    /// <summary>Expose an arbitrary HOST-owned texture view to ImGui draws under
    /// <paramref name="id"/> (use the id as <c>ImTextureID</c>). The view stays the caller's to
    /// keep alive and dispose; this renderer only maps it.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="id"/> is below
    /// <see cref="FirstHostTextureId"/>, where it could collide with an ImGui-owned texture.</exception>
    public void RegisterTexture(ulong id, TextureView view)
    {
        if (id < FirstHostTextureId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(id), id, $"Host texture ids start at {FirstHostTextureId} — below that is ImGui's own id space.");
        }
        _textures[id] = view;
        ReleaseBindGroup(id);
    }

    /// <summary>Removes a host texture registration and its cached bind group.</summary>
    /// <remarks>Call before destroying the host view. ImGui-owned textures must retire through
    /// Destroy operations to preserve their delayed resource and lookup lifetime.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="id"/> is below
    /// <see cref="FirstHostTextureId"/>, so it belongs to ImGui rather than the host.</exception>
    public void UnregisterTexture(ulong id)
    {
        if (id < FirstHostTextureId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(id), id, $"Host texture ids start at {FirstHostTextureId}; an ImGui-owned texture is retired by its Destroy op.");
        }
        _textures.Remove(id);
        ReleaseBindGroup(id);
    }

    /// <summary>Releases everything it created, delayed retirements included, and its reference to the device.</summary>
    /// <remarks>Idempotent, and called on the render thread; registered host textures remain host-owned.</remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var bindGroup in _bindGroups.Values) bindGroup.Dispose();
        _bindGroups.Clear();
        foreach (var (id, texture) in _ownedTextures) Release(texture, _textures[id]);
        _ownedTextures.Clear();
        foreach (var retired in _retiring) Release(retired.Texture, retired.View);
        _retiring.Clear();
        _textures.Clear();
        Release(_vertexBuffer);
        Release(_indexBuffer);
        Release(_uniformBuffer);
        _pipeline.Dispose();
        _bindGroupLayout.Dispose();
        _sampler.Dispose();
        _queue.Dispose();
        _device.Dispose();
    }

    private static void Release(Texture texture, TextureView view)
    {
        view.Dispose();
        texture.Destroy();
        texture.Dispose();
    }

    private static void Release(Paradise.WebGPU.Buffer buffer)
    {
        if (buffer == default) return;
        buffer.Destroy();
        buffer.Dispose();
    }

    private void ReleaseBindGroup(ulong textureId)
    {
        if (_bindGroups.Remove(textureId, out var bindGroup)) bindGroup.Dispose();
    }

    private void CreateTexture(in ImGuiTextureOp op)
    {
        // A replayed Create can name a live ID; retire its old allocation before replacing it.
        RetireTexture(op.TextureId);
        var texture = _device.CreateTexture(new TextureDescriptor
        {
            Label = Encoding.UTF8.GetBytes($"ImGui.Texture{op.TextureId}"),
            Size = new Extent3D { Width = op.Width, Height = op.Height },
            Format = TextureFormat.RGBA8Unorm,
            Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst,
            Dimension = TextureDimension._2D,
        });
        _ownedTextures[op.TextureId] = texture;
        _textures[op.TextureId] = texture.CreateView();
        ReleaseBindGroup(op.TextureId);
        Write(texture, op);
    }

    private void UpdateTexture(in ImGuiTextureOp op)
    {
        if (!_ownedTextures.TryGetValue(op.TextureId, out var texture))
        {
            // Missing Create or Update after Destroy violates the ordered texture protocol.
            throw new InvalidOperationException(
                $"ImGui texture {op.TextureId} was updated before it was created. Its Create op " +
                $"never reached {nameof(ApplyTextureOps)}: pass the same list to every " +
                "AcquireForRender and let ApplyTextureOps be the only thing that clears it.");
        }
        Write(texture, op);
    }

    private void Write(Texture texture, in ImGuiTextureOp op)
    {
        var destination = new TexelCopyTextureInfo
        {
            Texture = texture,
            Origin = new Origin3D { X = op.X, Y = op.Y },
        };
        var layout = new TexelCopyBufferLayout
        {
            BytesPerRow = op.Width * ImGuiTextureOp.BytesPerPixel,
            RowsPerImage = op.Height,
        };
        _queue.WriteTexture(destination, op.Pixels.Span, layout, new Extent3D { Width = op.Width, Height = op.Height });
    }

    /// <summary>Retires a texture and its lookup entry after DestroyDelayFrames.</summary>
    /// <remarks>Repeated snapshots may still name the ID while a Destroy operation arrives;
    /// removing its lookup early would hide their glyphs.</remarks>
    private void RetireTexture(ulong id)
    {
        if (!_ownedTextures.Remove(id, out var texture)) return;
        _retiring.Add(new RetiredTexture(id, texture, _textures[id], DestroyDelayFrames));
    }

    private void AgeRetiredTextures()
    {
        for (var i = _retiring.Count - 1; i >= 0; i--)
        {
            var retired = _retiring[i];
            if (retired.FramesLeft > 1)
            {
                _retiring[i] = retired with { FramesLeft = retired.FramesLeft - 1 };
                continue;
            }
            // Only drop the lookup if it still names the texture being freed: CreateTexture
            // retires an id it is about to re-register, and that newer entry has to outlive its
            // predecessor's wait.
            if (_textures.TryGetValue(retired.Id, out var current) && current == retired.View)
            {
                _textures.Remove(retired.Id);
                ReleaseBindGroup(retired.Id);
            }
            Release(retired.Texture, retired.View);
            _retiring.RemoveAt(i);
        }
    }

    /// <param name="View">The view registered when the texture was retired, so aging can tell a
    /// stale entry from one a later Create put back under the same id.</param>
    private readonly record struct RetiredTexture(ulong Id, Texture Texture, TextureView View, int FramesLeft);

    /// <summary>Record one snapshot into <paramref name="encoder"/>, compositing over
    /// <paramref name="target"/>. Render thread only.</summary>
    public void Render(CommandEncoder encoder, TextureView target, uint targetWidth, uint targetHeight, ImGuiDrawSnapshot snapshot)
    {
        if (snapshot.CommandCount == 0 || snapshot.VertexBytes == 0 ||
            snapshot.DisplaySize.X <= 0 || snapshot.DisplaySize.Y <= 0)
        {
            return;
        }

        EnsureBuffer(ref _vertexBuffer, ref _vertexCapacity, (ulong)snapshot.VertexBytes, BufferUsage.Vertex | BufferUsage.CopyDst, "ImGui.VB"u8);
        EnsureBuffer(ref _indexBuffer, ref _indexCapacity, (ulong)snapshot.IndexBytes, BufferUsage.Index | BufferUsage.CopyDst, "ImGui.IB"u8);
        _queue.WriteBuffer<byte>(_vertexBuffer, 0, snapshot.Vertices.AsSpan(0, snapshot.VertexBytes));
        _queue.WriteBuffer<byte>(_indexBuffer, 0, snapshot.Indices.AsSpan(0, AlignIndexBytes(snapshot.IndexBytes)));
        var projection = Orthographic(snapshot);
        _queue.WriteBuffer(_uniformBuffer, 0, new ReadOnlySpan<Matrix4x4>(in projection));

        // The descriptor takes a span, so the attachment stays on the stack rather than in an array per frame.
        var color = new RenderPassColorAttachment { View = target, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store };
        using var pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "ImGui"u8,
            ColorAttachments = new ReadOnlySpan<RenderPassColorAttachment>(in color),
        });
        pass.SetPipeline(_pipeline);
        pass.SetVertexBuffer(0, _vertexBuffer, 0, _vertexCapacity);
        pass.SetIndexBuffer(_indexBuffer, IndexFormat.Uint16, 0, _indexCapacity);

        var clipScale = snapshot.FramebufferScale;
        var clipOffset = snapshot.DisplayPosition;
        for (var i = 0; i < snapshot.CommandCount; i++)
        {
            var command = snapshot.Commands[i];
            var x0 = (command.ClipRect.X - clipOffset.X) * clipScale.X;
            var y0 = (command.ClipRect.Y - clipOffset.Y) * clipScale.Y;
            var x1 = (command.ClipRect.Z - clipOffset.X) * clipScale.X;
            var y1 = (command.ClipRect.W - clipOffset.Y) * clipScale.Y;
            var sx = (uint)Math.Clamp(x0, 0, targetWidth);
            var sy = (uint)Math.Clamp(y0, 0, targetHeight);
            var sw = (uint)Math.Clamp(x1, 0, targetWidth) - sx;
            var sh = (uint)Math.Clamp(y1, 0, targetHeight) - sy;
            if (sw == 0 || sh == 0) continue;
            if (!TryGetBindGroup(command.TextureId, out var bindGroup)) continue;

            pass.SetScissorRect(sx, sy, sw, sh);
            pass.SetBindGroup(0, bindGroup);
            pass.DrawIndexed(command.ElementCount, 1, command.IndexOffset, (int)command.VertexOffset, 0);
        }
        pass.End();
    }

    private static int AlignIndexBytes(int bytes) => (bytes + 3) & ~3; // WriteBuffer needs 4B multiples

    private static Matrix4x4 Orthographic(ImGuiDrawSnapshot snapshot)
    {
        var left = snapshot.DisplayPosition.X;
        var right = left + snapshot.DisplaySize.X;
        var top = snapshot.DisplayPosition.Y;
        var bottom = top + snapshot.DisplaySize.Y;
        // Column-major (WGSL mat4x4 memory order: the sixteen floats in M11..M44 order), z pinned to 0.5.
        return new Matrix4x4(
            2f / (right - left), 0f, 0f, 0f,
            0f, 2f / (top - bottom), 0f, 0f,
            0f, 0f, 1f, 0f,
            (right + left) / (left - right), (top + bottom) / (bottom - top), 0.5f, 1f);
    }

    private void EnsureBuffer(ref Paradise.WebGPU.Buffer buffer, ref ulong capacity, ulong needed, BufferUsage usage, ReadOnlySpan<byte> label)
    {
        needed = (needed + 3ul) & ~3ul;
        if (buffer != default && capacity >= needed) return;
        Release(buffer);
        capacity = Math.Max(64 * 1024, System.Numerics.BitOperations.RoundUpToPowerOf2(needed));
        buffer = _device.CreateBuffer(new BufferDescriptor
        {
            Label = label,
            Size = capacity,
            Usage = usage,
        });
    }

    /// <summary>Gets a registered texture's bind group, or returns false to skip the
    /// draw.</summary>
    /// <remarks>Missing IDs include expired retirements and unregistered textures; skip those commands
    /// rather than substituting an unrelated image.</remarks>
    private bool TryGetBindGroup(ulong textureId, out BindGroup bindGroup)
    {
        if (_bindGroups.TryGetValue(textureId, out var cached))
        {
            bindGroup = cached;
            return true;
        }
        if (!_textures.TryGetValue(textureId, out var view))
        {
            bindGroup = default;
            return false;
        }
        bindGroup = _device.CreateBindGroup(new BindGroupDescriptor
        {
            Label = "ImGui.BindGroup"u8,
            Layout = _bindGroupLayout,
            Entries =
            [
                new BindGroupEntry { Binding = 0, Buffer = _uniformBuffer, Offset = 0, Size = 64 },
                new BindGroupEntry { Binding = 1, TextureView = view },
                new BindGroupEntry { Binding = 2, Sampler = _sampler },
            ],
        });
        _bindGroups[textureId] = bindGroup;
        return true;
    }

    private static ReadOnlySpan<byte> Wgsl => """
        struct Uniforms { mvp: mat4x4<f32> }
        @group(0) @binding(0) var<uniform> u: Uniforms;
        @group(0) @binding(1) var tex: texture_2d<f32>;
        @group(0) @binding(2) var samp: sampler;

        struct VsOut {
            @builtin(position) pos: vec4<f32>,
            @location(0) uv: vec2<f32>,
            @location(1) color: vec4<f32>,
        }

        @vertex fn vs_main(
            @location(0) pos: vec2<f32>,
            @location(1) uv: vec2<f32>,
            @location(2) color: vec4<f32>) -> VsOut {
            var o: VsOut;
            o.pos = u.mvp * vec4<f32>(pos, 0.0, 1.0);
            o.uv = uv;
            o.color = color;
            return o;
        }

        @fragment fn fs_main(i: VsOut) -> @location(0) vec4<f32> {
            return i.color * textureSample(tex, samp, i.uv);
        }
        """u8;
}
