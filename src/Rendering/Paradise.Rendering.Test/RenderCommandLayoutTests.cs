using System.Runtime.CompilerServices;

namespace Paradise.Rendering.Test;

/// <summary>Checks the actual RenderCommand size against its declared layout.</summary>
/// <remarks>The CLR silently expands explicit structs whose fields exceed Size; assert the 48-byte
/// layout so new payloads cannot change the command stride unnoticed.</remarks>
public class RenderCommandLayoutTests
{
    [Test]
    public async Task render_command_size_matches_declared_layout()
    {
        await Assert.That(Unsafe.SizeOf<RenderCommand>()).IsEqualTo(48);
    }

    [Test]
    public async Task opcode_values_are_the_wire_contract()
    {
        // The numeric kind values are decoded as opcodes by paradise-webgpu.js — pinning them
        // here makes an accidental reorder a test failure instead of a browser-only corruption.
        var expected = new Dictionary<RenderCommandKind, byte>
        {
            [RenderCommandKind.BeginPass] = 0,
            [RenderCommandKind.EndPass] = 1,
            [RenderCommandKind.SetPipeline] = 2,
            [RenderCommandKind.SetVertexBuffer] = 3,
            [RenderCommandKind.SetIndexBuffer] = 4,
            [RenderCommandKind.SetBindGroup] = 5,
            [RenderCommandKind.Draw] = 6,
            [RenderCommandKind.DrawIndexed] = 7,
            [RenderCommandKind.SetViewport] = 8,
            [RenderCommandKind.BeginComputePass] = 9,
            [RenderCommandKind.EndComputePass] = 10,
            [RenderCommandKind.SetComputePipeline] = 11,
            [RenderCommandKind.Dispatch] = 12,
            [RenderCommandKind.DrawIndexedIndirect] = 13,
            [RenderCommandKind.HostPass] = 14,
            [RenderCommandKind.SetScissorRect] = 15,
            [RenderCommandKind.MultiDrawIndexedIndirect] = 16,
        };
        foreach (var (kind, opcode) in expected)
        {
            await Assert.That((byte)kind).IsEqualTo(opcode);
        }
    }

    [Test]
    public async Task compute_payloads_fit_within_the_struct()
    {
        await Assert.That(Unsafe.SizeOf<SetComputePipelinePayload>()).IsEqualTo(16);
        await Assert.That(Unsafe.SizeOf<DispatchCommand>()).IsEqualTo(12);
        await Assert.That(Unsafe.SizeOf<RenderCommand>()).IsEqualTo(48);
    }

    [Test]
    public async Task scissor_rect_round_trips_through_the_command()
    {
        var command = RenderCommand.FromSetScissorRect(3, 5, 640, 360);
        await Assert.That(command.Kind).IsEqualTo(RenderCommandKind.SetScissorRect);
        await Assert.That(command.SetScissorRect).IsEqualTo(new SetScissorRectPayload(3, 5, 640, 360));
        await Assert.That(Unsafe.SizeOf<SetScissorRectPayload>()).IsEqualTo(16);
    }

    [Test]
    public async Task indirect_draw_preserves_the_full_buffer_handle_and_offset()
    {
        var buffer = new BufferHandle(17, 9);
        var draw = new DrawIndexedIndirectCommand(buffer, 1UL << 34);
        var command = RenderCommand.FromDrawIndexedIndirect(draw);
        await Assert.That(command.Kind).IsEqualTo(RenderCommandKind.DrawIndexedIndirect);
        await Assert.That(command.DrawIndexedIndirect).IsEqualTo(draw);
        await Assert.That(Unsafe.SizeOf<DrawIndexedIndirectCommand>()).IsEqualTo(24);
    }

    [Test]
    public async Task multi_draw_preserves_the_buffer_offset_and_count()
    {
        var draw = new MultiDrawIndexedIndirectCommand(new BufferHandle(4, 2), 1UL << 33, 77);
        var command = RenderCommand.FromMultiDrawIndexedIndirect(draw);
        await Assert.That(command.Kind).IsEqualTo(RenderCommandKind.MultiDrawIndexedIndirect);
        await Assert.That(command.MultiDrawIndexedIndirect).IsEqualTo(draw);
        await Assert.That(Unsafe.SizeOf<MultiDrawIndexedIndirectCommand>()).IsLessThanOrEqualTo(40);
    }

    [Test]
    public async Task largest_payload_set_vertex_buffer_fits_within_struct()
    {
        // SetVertexBufferPayload = (uint Slot, BufferHandle Buffer, ulong Offset, ulong Size)
        //   = 4 (Slot) + 16 (BufferHandle) + 4 (padding before the ulong fields)
        //     + 8 (Offset) + 8 (Size) = 40 bytes
        // Placed at FieldOffset(8), the struct needs at least 48 bytes total.
        var payloadSize = Unsafe.SizeOf<SetVertexBufferPayload>();
        await Assert.That(payloadSize).IsEqualTo(40);
        await Assert.That(Unsafe.SizeOf<RenderCommand>()).IsGreaterThanOrEqualTo(payloadSize + 8);
    }
}
