using System;
using WgCommandEncoder = Paradise.WebGPU.CommandEncoder;
using WgTextureView = Paradise.WebGPU.TextureView;

namespace Paradise.Rendering.WebGPU;

/// <summary>Records native WebGPU commands in a frame-graph host pass.</summary>
/// <remarks>The callback runs on the render thread and must load and store its target and close and release
/// all native passes before returning. The encoder and the target stay the renderer's: do not release them.
/// Keep captured resources alive until submission completes.</remarks>
public sealed class WebGpuHostPass(Action<WgCommandEncoder, WgTextureView> record) : HostRenderPass
{
    private readonly Action<WgCommandEncoder, WgTextureView> _record = record
        ?? throw new ArgumentNullException(nameof(record));

    internal void Record(WgCommandEncoder encoder, WgTextureView target) => _record(encoder, target);
}
