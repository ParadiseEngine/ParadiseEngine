using System;

namespace Paradise.Rendering;

/// <summary>Describes shader stages, vertex input, bindings and render-target state for a pipeline.</summary>
/// <remarks>This is the cache key used by the WebGPU backend's pipeline cache; the
/// <see cref="ContentHash"/> helper hashes everything except <see cref="Name"/>. Two descriptors
/// with the same content (regardless of label) are guaranteed to hash equal.</remarks>
public readonly struct PipelineDesc : IEquatable<PipelineDesc>
{
    public string? Name { get; init; }
    public ShaderHandle VertexShader { get; init; }
    public string VertexEntryPoint { get; init; }
    public ShaderHandle FragmentShader { get; init; }
    public string FragmentEntryPoint { get; init; }
    public ReadOnlyMemory<VertexBufferLayoutDesc> VertexLayouts { get; init; }
    public PrimitiveTopology Topology { get; init; }
    public IndexFormat StripIndexFormat { get; init; }
    public TextureFormat ColorFormat { get; init; }

    /// <summary>The formats of color attachments 1 and up, which the fragment stage writes as
    /// <c>SV_Target1</c> onward; empty for a pipeline with one color target.</summary>
    /// <remarks>Every color target takes <see cref="Blend"/>.</remarks>
    public ReadOnlyMemory<TextureFormat> AdditionalColorFormats { get; init; }
    public TextureFormat? DepthStencilFormat { get; init; }

    /// <summary>Depth write toggle — only meaningful when <see cref="DepthStencilFormat"/> is set.
    /// Defaults on so opaque pipelines get depth writes without opting in; blend pipelines
    /// typically set it false.</summary>
    public bool DepthWriteEnabled { get; init; } = true;

    /// <summary>Depth test — only meaningful when <see cref="DepthStencilFormat"/> is set.</summary>
    public CompareFunction DepthCompare { get; init; } = CompareFunction.Less;

    /// <summary>Color-target blend preset, for every color attachment.</summary>
    public BlendMode Blend { get; init; }

    /// <summary>Which faces rasterization discards.</summary>
    public CullMode Cull { get; init; }

    /// <summary>The winding of a front face, for culling and <c>SV_IsFrontFace</c>.</summary>
    public FrontFace FrontFace { get; init; }

    /// <summary>Whether the fragment stage writes <see cref="ColorFormat"/>; false for a depth-only
    /// pass whose fragment stage only discards, such as an alpha-tested shadow caster.</summary>
    public bool WritesColor { get; init; } = true;

    /// <summary>Samples per pixel of every attachment of the passes this pipeline draws in: 1, or 4 where
    /// <see cref="IRenderer.SupportsMultisampling"/>.</summary>
    public uint SampleCount { get; init; } = 1;

    public PipelineLayoutDesc? Layout { get; init; }

    // Explicit parameterless ctor so the DepthWriteEnabled/DepthCompare/SampleCount property initializers
    // run for object-initializer construction (struct field initializers require one). Entry
    // points default to empty — the backend falls back to vs_main/fs_main for empty strings.
    public PipelineDesc()
    {
        VertexEntryPoint = string.Empty;
        FragmentEntryPoint = string.Empty;
    }

    /// <summary>Throws unless <paramref name="sampleCount"/> is 1, or 4 on a backend that multisamples.</summary>
    public static void RequireSampleCount(uint sampleCount, bool supportsMultisampling)
    {
        if (sampleCount == 1) return;
        if (!supportsMultisampling)
            throw new NotSupportedException($"This backend draws one sample per pixel (asked for {sampleCount}); check IRenderer.SupportsMultisampling.");
        if (sampleCount != 4)
            throw new ArgumentOutOfRangeException(nameof(sampleCount), sampleCount, "A pipeline has 1 or 4 samples per pixel.");
    }

    public bool Equals(PipelineDesc other)
    {
        if (!VertexShader.Equals(other.VertexShader)) return false;
        if (!string.Equals(VertexEntryPoint, other.VertexEntryPoint, StringComparison.Ordinal)) return false;
        if (!FragmentShader.Equals(other.FragmentShader)) return false;
        if (!string.Equals(FragmentEntryPoint, other.FragmentEntryPoint, StringComparison.Ordinal)) return false;
        if (Topology != other.Topology) return false;
        if (StripIndexFormat != other.StripIndexFormat) return false;
        if (ColorFormat != other.ColorFormat) return false;
        if (!AdditionalColorFormats.Span.SequenceEqual(other.AdditionalColorFormats.Span)) return false;
        if (DepthStencilFormat != other.DepthStencilFormat) return false;
        if (DepthWriteEnabled != other.DepthWriteEnabled) return false;
        if (DepthCompare != other.DepthCompare) return false;
        if (Blend != other.Blend) return false;
        if (Cull != other.Cull) return false;
        if (FrontFace != other.FrontFace) return false;
        if (WritesColor != other.WritesColor) return false;
        if (SampleCount != other.SampleCount) return false;
        if (!PipelineLayoutContentEquals(Layout, other.Layout)) return false;
        return VertexLayoutsContentEquals(VertexLayouts.Span, other.VertexLayouts.Span);
    }

    public override bool Equals(object? obj) => obj is PipelineDesc d && Equals(d);

    /// <summary>Content hash excluding <see cref="Name"/>. Equal-by-content descriptors hash
    /// to the same value; name labels are debug aids only and never participate in cache identity.</summary>
    public int ContentHash()
    {
        var h = new HashCode();
        h.Add(VertexShader);
        h.Add(VertexEntryPoint, StringComparer.Ordinal);
        h.Add(FragmentShader);
        h.Add(FragmentEntryPoint, StringComparer.Ordinal);
        h.Add(Topology);
        h.Add(StripIndexFormat);
        h.Add(ColorFormat);
        foreach (var format in AdditionalColorFormats.Span) h.Add(format);
        h.Add(AdditionalColorFormats.Length);
        h.Add(DepthStencilFormat);
        h.Add(DepthWriteEnabled);
        h.Add(DepthCompare);
        h.Add(Blend);
        h.Add(Cull);
        h.Add(FrontFace);
        h.Add(WritesColor);
        h.Add(SampleCount);
        // Structural hash over PipelineLayoutDesc — `ShaderProgramLoader.BuildProgramDesc` mints a
        // fresh PipelineLayoutDesc per load, so reference identity defeated the cache for callers
        // that loaded the same shader twice (e.g. tests, future hot-reload). Walk the bind-group /
        // push-constant tree so the hash mirrors the structural Equals below.
        HashPipelineLayout(ref h, Layout);
        var vls = VertexLayouts.Span;
        h.Add(vls.Length);
        for (var i = 0; i < vls.Length; i++)
            HashVertexBufferLayout(ref h, vls[i]);
        return h.ToHashCode();
    }

    // Records' synthesized GetHashCode/Equals on array-typed properties uses reference identity,
    // so we walk the per-attribute fields explicitly. Two layouts with the same stride / step mode
    // / attribute content hash equally even when their backing arrays are distinct allocations.
    private static void HashVertexBufferLayout(ref HashCode h, VertexBufferLayoutDesc layout)
    {
        h.Add(layout.Stride);
        h.Add(layout.StepMode);
        var attrs = layout.Attributes;
        h.Add(attrs.Length);
        for (var i = 0; i < attrs.Length; i++)
        {
            h.Add(attrs[i].ShaderLocation);
            h.Add(attrs[i].Format);
            h.Add(attrs[i].Offset);
        }
    }

    // PipelineLayoutDesc is a record whose synthesized Equals uses reference identity on the
    // BindGroupLayoutDesc[] and PushConstantRangeDesc[] properties — so two independently-built
    // layouts with identical bindings would compare non-equal. Walk the arrays explicitly so the
    // pipeline cache hits on structural identity instead of on allocation identity.
    private static bool PipelineLayoutContentEquals(PipelineLayoutDesc? a, PipelineLayoutDesc? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (!BindGroupsContentEquals(a.Groups, b.Groups)) return false;
        return PushConstantsContentEquals(a.PushConstants, b.PushConstants);
    }

    private static bool BindGroupsContentEquals(BindGroupLayoutDesc[] a, BindGroupLayoutDesc[] b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.GroupIndex != y.GroupIndex) return false;
            if (!BindGroupEntriesContentEquals(x.Entries, y.Entries)) return false;
        }
        return true;
    }

    private static bool BindGroupEntriesContentEquals(BindGroupLayoutEntryDesc[] a, BindGroupLayoutEntryDesc[] b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Binding != y.Binding) return false;
            if (x.Visibility != y.Visibility) return false;
            if (x.Type != y.Type) return false;
            if (x.MinBufferSize != y.MinBufferSize) return false;
            if (x.HasDynamicOffset != y.HasDynamicOffset) return false;
            if (x.StorageFormat != y.StorageFormat) return false;
            if (x.Access != y.Access) return false;
            if (x.Count != y.Count) return false;
        }
        return true;
    }

    private static bool PushConstantsContentEquals(PushConstantRangeDesc[] a, PushConstantRangeDesc[] b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Visibility != y.Visibility) return false;
            if (x.Offset != y.Offset) return false;
            if (x.Size != y.Size) return false;
        }
        return true;
    }

    private static void HashPipelineLayout(ref HashCode h, PipelineLayoutDesc? layout)
    {
        if (layout is null)
        {
            h.Add(0);
            return;
        }
        var groups = layout.Groups;
        h.Add(groups.Length);
        for (var i = 0; i < groups.Length; i++)
        {
            h.Add(groups[i].GroupIndex);
            var entries = groups[i].Entries;
            h.Add(entries.Length);
            for (var j = 0; j < entries.Length; j++)
            {
                h.Add(entries[j].Binding);
                h.Add(entries[j].Visibility);
                h.Add(entries[j].Type);
                h.Add(entries[j].MinBufferSize);
                h.Add(entries[j].HasDynamicOffset);
                h.Add(entries[j].StorageFormat);
                h.Add(entries[j].Access);
                h.Add(entries[j].Count);
            }
        }
        var push = layout.PushConstants;
        h.Add(push.Length);
        for (var i = 0; i < push.Length; i++)
        {
            h.Add(push[i].Visibility);
            h.Add(push[i].Offset);
            h.Add(push[i].Size);
        }
    }

    private static bool VertexLayoutsContentEquals(ReadOnlySpan<VertexBufferLayoutDesc> a, ReadOnlySpan<VertexBufferLayoutDesc> b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Stride != y.Stride) return false;
            if (x.StepMode != y.StepMode) return false;
            if (x.Attributes.Length != y.Attributes.Length) return false;
            for (var k = 0; k < x.Attributes.Length; k++)
            {
                if (x.Attributes[k].ShaderLocation != y.Attributes[k].ShaderLocation) return false;
                if (x.Attributes[k].Format != y.Attributes[k].Format) return false;
                if (x.Attributes[k].Offset != y.Attributes[k].Offset) return false;
            }
        }
        return true;
    }

    public override int GetHashCode() => ContentHash();

    public static bool operator ==(PipelineDesc a, PipelineDesc b) => a.Equals(b);
    public static bool operator !=(PipelineDesc a, PipelineDesc b) => !a.Equals(b);
}
