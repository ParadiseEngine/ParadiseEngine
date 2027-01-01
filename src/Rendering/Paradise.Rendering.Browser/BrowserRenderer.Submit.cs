using System;
using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace Paradise.Rendering.Browser;

/// <summary>Submits a validated command stream to JavaScript as one little-endian buffer.</summary>
/// <remarks>Managed handles resolve to JS resource indices while encoding, preserving stale-handle
/// checks without exposing the managed struct layout. One interop call avoids per-draw boundary
/// crossings.</remarks>
[SupportedOSPlatform("browser")]
public sealed partial class BrowserRenderer
{
    private const int PassStride = BrowserFrameLayout.PassStride;
    private const int OpStride = BrowserFrameLayout.OpStride;

    private byte[] _frameBuffer = new byte[OpStride * 256];

    /// <summary>Encode and submit one frame's worth of passes and commands.</summary>
    /// <remarks>The frame always goes out: a pipeline it binds that the browser is still building is built again
    /// synchronously. A caller that can render the frame again uses <see cref="TrySubmit"/>, which costs no second build.</remarks>
    /// <exception cref="InvalidOperationException">The stream is malformed: nested or unclosed
    /// passes, commands issued outside a pass, an out-of-range pass index, or a pipeline whose
    /// depth state does not match the active pass.</exception>
    /// <exception cref="StaleHandleException">A command references a destroyed resource.</exception>
    public void Submit(in RenderCommandStream stream) => SubmitCore(in stream, isFrame: true, mayHold: false);

    /// <summary>Submits as <see cref="Submit"/> does, unless a pipeline the frame binds is still being built: then
    /// nothing of it runs and the answer is false.</summary>
    /// <remarks>Pipelines build in parallel while the canvas keeps its last picture; render the frame again on the next
    /// animation frame until it goes out.</remarks>
    /// <inheritdoc cref="Submit" path="/exception"/>
    public bool TrySubmit(in RenderCommandStream stream) => SubmitCore(in stream, isFrame: true, mayHold: true);

    /// <summary>Offscreen-only submit. The JS side would happily take it unchanged (its
    /// getCurrentTexture is lazy and per-frame), but the backbuffer check runs anyway: both backends
    /// share <see cref="RenderCommandStreamValidator"/>, so a stream that works in the browser cannot
    /// die on desktop.</summary>
    public void SubmitOffscreen(in RenderCommandStream stream) => SubmitCore(in stream, isFrame: false, mayHold: false);

    /// <summary>Completes once the GPU has finished the last frame rendered, so that its picture is on the canvas.</summary>
    /// <remarks>Where <see cref="TrySubmit"/> held that frame back, or none was rendered yet, it completes with the next
    /// frame that goes out: keep rendering while awaiting it. Offscreen submissions do not count as frames.</remarks>
    /// <exception cref="System.Runtime.InteropServices.JavaScript.JSException">The renderer was disposed before a frame
    /// went out.</exception>
    public Task WaitForFrameDrawnAsync()
    {
        ThrowIfDisposed();
        return FrameDrawnJs();
    }

    private bool SubmitCore(in RenderCommandStream stream, bool isFrame, bool mayHold)
    {
        ThrowIfDisposed();
        RenderCommandStreamValidator.Validate(in stream, allowBackbuffer: isFrame, _pipelineHasDepth);

        var passes = stream.Passes.Span;
        var commands = stream.Commands.Span;
        var required = passes.Length * PassStride + commands.Length * OpStride;
        if (_frameBuffer.Length < required)
            Array.Resize(ref _frameBuffer, Math.Max(required, _frameBuffer.Length * 2));
        var frame = _frameBuffer.AsSpan(0, required);
        frame.Clear();

        for (var i = 0; i < passes.Length; i++)
            EncodePass(frame.Slice(i * PassStride, PassStride), passes[i]);

        var opBase = passes.Length * PassStride;
        for (var i = 0; i < commands.Length; i++)
        {
            ref readonly var cmd = ref commands[i];
            var op = frame.Slice(opBase + i * OpStride, OpStride);
            op[0] = (byte)cmd.Kind;
            switch (cmd.Kind)
            {
                // The browser skips native host callbacks; the opcode alone keeps the op table aligned.
                case RenderCommandKind.HostPass:
                case RenderCommandKind.EndPass:
                case RenderCommandKind.BeginComputePass:
                case RenderCommandKind.EndComputePass:
                    break;
                case RenderCommandKind.BeginPass:
                    WriteU32(op, 4, (uint)cmd.BeginPass.PassIndex);
                    break;
                case RenderCommandKind.SetComputePipeline:
                {
                    var handle = cmd.SetComputePipeline.Pipeline;
                    WriteU32(op, 4, _computePipelines.Resolve(handle.Index, handle.Generation, "ComputePipeline"));
                    break;
                }
                case RenderCommandKind.Dispatch:
                {
                    var d = cmd.Dispatch;
                    WriteU32(op, 4, d.WorkgroupCountX);
                    WriteU32(op, 8, d.WorkgroupCountY);
                    WriteU32(op, 12, d.WorkgroupCountZ);
                    break;
                }
                case RenderCommandKind.SetPipeline:
                {
                    var handle = cmd.SetPipeline.Pipeline;
                    WriteU32(op, 4, _pipelines.Resolve(handle.Index, handle.Generation, "Pipeline"));
                    break;
                }
                case RenderCommandKind.SetVertexBuffer:
                {
                    var p = cmd.SetVertexBuffer;
                    WriteU32(op, 4, p.Slot);
                    WriteU32(op, 8, _buffers.Resolve(p.Buffer.Index, p.Buffer.Generation, "Buffer"));
                    WriteF64(op, 32, p.Offset);
                    WriteF64(op, 40, p.Size);
                    break;
                }
                case RenderCommandKind.SetIndexBuffer:
                {
                    var p = cmd.SetIndexBuffer;
                    WriteU32(op, 4, _buffers.Resolve(p.Buffer.Index, p.Buffer.Generation, "Buffer"));
                    WriteU32(op, 8, p.Format == IndexFormat.Uint16 ? 0u : 1u);
                    WriteF64(op, 32, p.Offset);
                    WriteF64(op, 40, p.Size);
                    break;
                }
                case RenderCommandKind.SetBindGroup:
                {
                    // Pass-kind agnostic: GPUComputePassEncoder.setBindGroup has the same shape.
                    var p = cmd.SetBindGroup;
                    WriteU32(op, 4, p.GroupIndex);
                    WriteU32(op, 8, _bindGroups.Resolve(p.Group.Index, p.Group.Generation, "BindGroup"));
                    WriteU32(op, 12, p.HasDynamicOffset ? 1u : 0u);
                    WriteU32(op, 16, p.DynamicOffset);
                    break;
                }
                case RenderCommandKind.Draw:
                {
                    var d = cmd.Draw;
                    WriteU32(op, 4, d.VertexCount);
                    WriteU32(op, 8, d.InstanceCount);
                    WriteU32(op, 12, d.FirstVertex);
                    WriteU32(op, 16, d.FirstInstance);
                    break;
                }
                case RenderCommandKind.DrawIndexed:
                {
                    var d = cmd.DrawIndexed;
                    WriteU32(op, 4, d.IndexCount);
                    WriteU32(op, 8, d.InstanceCount);
                    WriteU32(op, 12, d.FirstIndex);
                    WriteI32(op, 16, d.BaseVertex);
                    WriteU32(op, 20, d.FirstInstance);
                    break;
                }
                case RenderCommandKind.DrawIndexedIndirect:
                {
                    var d = cmd.DrawIndexedIndirect;
                    WriteU32(op, 4, _buffers.Resolve(d.Buffer.Index, d.Buffer.Generation, "Buffer"));
                    WriteF64(op, 32, d.Offset);
                    break;
                }
                case RenderCommandKind.SetViewport:
                {
                    var v = cmd.SetViewport;
                    WriteF32(op, 4, v.X);
                    WriteF32(op, 8, v.Y);
                    WriteF32(op, 12, v.Width);
                    WriteF32(op, 16, v.Height);
                    WriteF32(op, 20, v.MinDepth);
                    WriteF32(op, 24, v.MaxDepth);
                    break;
                }
                case RenderCommandKind.MultiDrawIndexedIndirect:
                {
                    var d = cmd.MultiDrawIndexedIndirect;
                    WriteU32(op, 4, _buffers.Resolve(d.Buffer.Index, d.Buffer.Generation, "Buffer"));
                    WriteU32(op, 8, d.DrawCount);
                    WriteF64(op, 32, d.Offset);
                    break;
                }
                case RenderCommandKind.SetScissorRect:
                {
                    var s = cmd.SetScissorRect;
                    WriteU32(op, 4, s.X);
                    WriteU32(op, 8, s.Y);
                    WriteU32(op, 12, s.Width);
                    WriteU32(op, 16, s.Height);
                    break;
                }
                // Each needs a capability this backend reports false, so a stream that checked it never holds one.
                case RenderCommandKind.MultiDrawIndexedIndirectCount:
                case RenderCommandKind.DrawMeshTasks:
                case RenderCommandKind.SetRayTracingPipeline:
                case RenderCommandKind.TraceRays:
                    throw new NotSupportedException($"{cmd.Kind} needs a native backend; browsers offer no such feature.");
                default:
                    throw new InvalidOperationException($"Unknown RenderCommandKind '{cmd.Kind}'.");
            }
        }

        return SubmitFrameJs(new ArraySegment<byte>(_frameBuffer, 0, required), passes.Length, commands.Length, isFrame, mayHold);
    }

    /// <remarks>The record: the color count, the depth attachment from byte 4, then one
    /// <see cref="BrowserFrameLayout.ColorStride"/>-byte slot per color attachment from
    /// <see cref="BrowserFrameLayout.ColorsOffset"/>, each targeting the backbuffer, or an offscreen
    /// view when ColorView is set, and ending with the view it is resolved into or -1.
    /// paradise-webgpu.js decodes the same layout.</remarks>
    private void EncodePass(Span<byte> record, RenderPassDesc pass)
    {
        var colorCount = pass.ColorAttachmentCount;
        WriteU32(record, 0, (uint)colorCount);
        for (var slot = 0; slot < colorCount; slot++)
        {
            var color = pass[slot];
            var at = BrowserFrameLayout.ColorsOffset + slot * BrowserFrameLayout.ColorStride;
            WriteU32(record, at, (uint)LoadOpCode(color.Load));
            WriteU32(record, at + 4, (uint)StoreOpCode(color.Store));
            WriteI32(record, at + 8, color.ColorView.IsValid
                ? (int)_textureViews.Resolve(color.ColorView.Index, color.ColorView.Generation, "TextureView")
                : -1);
            WriteF32(record, at + 12, (float)color.ClearValue.R);
            WriteF32(record, at + 16, (float)color.ClearValue.G);
            WriteF32(record, at + 20, (float)color.ClearValue.B);
            WriteF32(record, at + 24, (float)color.ClearValue.A);
            WriteI32(record, at + 28, color.ResolveView.IsValid
                ? (int)_textureViews.Resolve(color.ResolveView.Index, color.ResolveView.Generation, "TextureView")
                : -1);
        }

        if (pass.Depth is not { } depth)
        {
            WriteU32(record, 4, 0u);
            return;
        }
        WriteU32(record, 4, 1u);
        WriteU32(record, 8, _textures.Resolve(depth.DepthTexture.Index, depth.DepthTexture.Generation, "Texture"));
        // An explicit view renders into one layer of a depth array; without one the texture's own
        // full view is the target.
        WriteI32(record, 12, depth.DepthView.IsValid
            ? (int)_textureViews.Resolve(depth.DepthView.Index, depth.DepthView.Generation, "TextureView")
            : -1);
        WriteU32(record, 16, (uint)LoadOpCode(depth.DepthLoad));
        WriteU32(record, 20, (uint)StoreOpCode(depth.DepthStore));
        WriteF32(record, 24, depth.ClearDepth);
    }

    // Unknown enum values fail during encoding rather than silently becoming Load/Store.
    private static int LoadOpCode(LoadOp op) => op switch
    {
        LoadOp.Load => 0,
        LoadOp.Clear => 1,
        _ => throw new NotSupportedException($"LoadOp '{op}' has no WebGPU mapping."),
    };

    private static int StoreOpCode(StoreOp op) => op switch
    {
        StoreOp.Store => 0,
        StoreOp.Discard => 1,
        _ => throw new NotSupportedException($"StoreOp '{op}' has no WebGPU mapping."),
    };

    private static void WriteU32(Span<byte> record, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(record[offset..], value);

    private static void WriteI32(Span<byte> record, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(record[offset..], value);

    private static void WriteF32(Span<byte> record, int offset, float value) =>
        BinaryPrimitives.WriteSingleLittleEndian(record[offset..], value);

    // Buffer offsets and sizes ride as doubles: they are ulong on the contract, and a JS number
    // represents every value a real GPU buffer can address exactly.
    private static void WriteF64(Span<byte> record, int offset, ulong value) =>
        BinaryPrimitives.WriteDoubleLittleEndian(record[offset..], value);
}

/// <summary>Record strides of the frame buffer, mirrored by paradise-webgpu.js.</summary>
/// <remarks>Fixed-size records keep the JS decoder a flat indexed loop with no cursor bookkeeping.
/// Platform-neutral so the wire-contract tests can read them off the browser.</remarks>
internal static class BrowserFrameLayout
{
    /// <summary>The color count and depth attachment, then up to eight color attachments.</summary>
    public const int PassStride = 288;
    public const int OpStride = 48;
    public const int ColorsOffset = 28;
    public const int ColorStride = 32;
}
