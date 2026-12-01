namespace Paradise.Rendering.Pbr;

/// <summary>Binds a draw's vertex and index ranges, which a pooled primitive takes from buffers it shares.</summary>
internal static class GeometryBinding
{
    public static void SetGeometry(ref this RenderCommandEncoder encoder, PbrPrimitive primitive)
    {
        encoder.SetVertexBuffer(0, primitive.VertexBuffer, primitive.VertexByteOffset, primitive.VertexByteLength);
        encoder.SetIndexBuffer(primitive.IndexBuffer, IndexFormat.Uint32, primitive.IndexByteOffset, primitive.IndexByteLength);
    }

    public static void SetGeometry(ref this RenderCommandEncoder encoder, in DepthGeometry geometry)
    {
        encoder.SetVertexBuffer(0, geometry.VertexBuffer, geometry.VertexByteOffset, geometry.VertexByteLength);
        encoder.SetIndexBuffer(geometry.IndexBuffer, IndexFormat.Uint32, geometry.IndexByteOffset, geometry.IndexByteLength);
    }

    /// <summary>Binds a GPU-driven group's whole buffers: its indirect records carry the base vertex and first index.</summary>
    public static void SetGeometry(ref this RenderCommandEncoder encoder, in GpuDrawGroup group)
    {
        encoder.SetVertexBuffer(0, group.VertexBuffer, 0, group.VertexBytes);
        encoder.SetIndexBuffer(group.IndexBuffer, IndexFormat.Uint32, 0, group.IndexBytes);
    }
}
