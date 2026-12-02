using System;

namespace Paradise.Rendering;

/// <summary>Which resource field of a <see cref="BindGroupEntryDesc"/> is live.</summary>
public enum BindGroupEntryKind : byte
{
    Buffer = 0,
    Texture,
    Sampler,
    TextureView,
    AccelerationStructure,
}

/// <summary>One resource bound into a bind group. Flat struct (no boxing): <see cref="Kind"/>
/// selects which handle field is meaningful; construct via the factory methods.</summary>
public readonly record struct BindGroupEntryDesc(
    uint Binding,
    BindGroupEntryKind Kind,
    BufferHandle Buffer,
    ulong Offset,
    ulong Size,
    TextureHandle Texture,
    SamplerHandle Sampler,
    TextureViewHandle View = default,
    AccelerationStructureHandle AccelerationStructure = default,
    uint ArrayElement = 0)
{
    /// <summary>Bind a buffer range. <paramref name="size"/> is the bound window (for a
    /// dynamic-offset entry this is the per-draw payload size, not the aligned ring stride or whole buffer).</summary>
    public static BindGroupEntryDesc ForBuffer(uint binding, BufferHandle buffer, ulong offset, ulong size) =>
        new(binding, BindGroupEntryKind.Buffer, buffer, offset, size, default, default);

    public static BindGroupEntryDesc ForTexture(uint binding, TextureHandle texture) =>
        new(binding, BindGroupEntryKind.Texture, default, 0, 0, texture, default);

    public static BindGroupEntryDesc ForSampler(uint binding, SamplerHandle sampler) =>
        new(binding, BindGroupEntryKind.Sampler, default, 0, 0, default, sampler);

    /// <summary>Bind a specific texture view (a chosen dimension / array-layer range) rather than
    /// the texture's default view — e.g. a D2Array view of a shadow-map array.</summary>
    public static BindGroupEntryDesc ForTextureView(uint binding, TextureViewHandle view) =>
        new(binding, BindGroupEntryKind.TextureView, default, 0, 0, default, default, view);

    /// <summary>Bind a top-level acceleration structure for ray queries or a ray-tracing pipeline.</summary>
    public static BindGroupEntryDesc ForAccelerationStructure(uint binding, AccelerationStructureHandle structure) =>
        new(binding, BindGroupEntryKind.AccelerationStructure, default, 0, 0, default, default, default, structure);

    /// <summary>Bind <paramref name="view"/> as element <paramref name="element"/> of a texture array binding,
    /// such as a bindless table whose layout entry has <see cref="BindGroupLayoutEntryDesc.Count"/> zero.</summary>
    public static BindGroupEntryDesc ForTextureViewElement(uint binding, uint element, TextureViewHandle view) =>
        new(binding, BindGroupEntryKind.TextureView, default, 0, 0, default, default, view, default, element);

    /// <summary>Bind <paramref name="texture"/>'s default view as element <paramref name="element"/> of a texture array binding.</summary>
    public static BindGroupEntryDesc ForTextureElement(uint binding, uint element, TextureHandle texture) =>
        new(binding, BindGroupEntryKind.Texture, default, 0, 0, texture, default, default, default, element);
}

/// <summary>Creation parameters for a bind group: the single group layout it instantiates plus
/// the resources for each of that layout's bindings. The backend resolves the layout through its
/// content-keyed bind-group-layout cache, so a bind group built from the same
/// <see cref="BindGroupLayoutDesc"/> content as a pipeline's group is guaranteed compatible.</summary>
public readonly record struct BindGroupDesc(
    string? Name,
    BindGroupLayoutDesc Layout,
    ReadOnlyMemory<BindGroupEntryDesc> Entries);
