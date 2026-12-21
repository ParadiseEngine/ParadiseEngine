namespace Paradise.Rendering.Pbr;

/// <summary>A texture a generated parameters type binds, with the dimension and format its property checks.</summary>
/// <remarks>The caller keeps the texture alive for as long as a material binds it; <c>default</c> is unset, which binds white
/// for a <c>Texture2D</c>.</remarks>
public readonly record struct MaterialTexture
{
    private MaterialTexture(TextureHandle texture, TextureViewHandle view, TextureViewDimension dimension, TextureFormat format,
        bool multisampled)
    {
        Texture = texture;
        View = view;
        Dimension = dimension;
        Format = format;
        Multisampled = multisampled;
    }

    /// <summary>The texture bound through its default view; invalid when <see cref="View"/> is bound instead.</summary>
    public TextureHandle Texture { get; }

    /// <summary>The view bound; invalid when <see cref="Texture"/>'s default view is bound.</summary>
    public TextureViewHandle View { get; }

    public TextureViewDimension Dimension { get; }
    public TextureFormat Format { get; }
    public bool Multisampled { get; }

    /// <summary>Whether a texture was given.</summary>
    public bool IsSet => Texture.IsValid || View.IsValid;

    /// <summary><paramref name="texture"/>, created from <paramref name="desc"/>, through its default view: 2D, a 2D array
    /// when it has several layers, or 3D.</summary>
    /// <exception cref="ArgumentException">A 1D texture, which no material binding samples.</exception>
    public static MaterialTexture Of(TextureHandle texture, in TextureDesc desc)
    {
        var dimension = desc.Dimension switch
        {
            TextureDimension.D2 => desc.DepthOrArrayLayers > 1 ? TextureViewDimension.D2Array : TextureViewDimension.D2,
            TextureDimension.D3 => TextureViewDimension.D3,
            _ => throw new ArgumentException($"Texture '{desc.Name}' is {desc.Dimension}; materials sample 2D, 2D array or 3D textures.", nameof(desc)),
        };
        return new MaterialTexture(texture, default, dimension, desc.Format, desc.SampleCount > 1);
    }

    /// <summary><paramref name="view"/>, created by <paramref name="viewDesc"/> over a texture of <paramref name="format"/>.</summary>
    public static MaterialTexture Of(TextureViewHandle view, in TextureViewDesc viewDesc, TextureFormat format) =>
        new(default, view, viewDesc.Dimension, format, multisampled: false);

    /// <summary>Whether a binding of <paramref name="type"/> can sample this texture; otherwise why not.</summary>
    internal string? Refusal(BindingResourceType type)
    {
        var wanted = type switch
        {
            BindingResourceType.SampledTexture or BindingResourceType.UnfilterableFloatTexture => TextureViewDimension.D2,
            BindingResourceType.SampledTextureArray or BindingResourceType.DepthTextureArray => TextureViewDimension.D2Array,
            BindingResourceType.SampledTexture3D => TextureViewDimension.D3,
            _ => (TextureViewDimension?)null,
        };
        if (wanted is null) return $"its binding is a {type}, which takes no texture";
        if (Dimension != wanted) return $"it samples a {wanted} view, not {Dimension}";
        if (Multisampled) return "it samples a single-sampled texture, not a multisampled one";
        if (Format == TextureFormat.Undefined) return "the texture's format is undefined";
        var depth = Format is TextureFormat.Depth32Float or TextureFormat.Depth24PlusStencil8;
        return type switch
        {
            BindingResourceType.DepthTextureArray when !depth => $"it samples a depth format, not {Format}",
            BindingResourceType.DepthTextureArray => null,
            // WebGPU reads a depth texture as unfilterable float (textureLoad), and any float format besides.
            BindingResourceType.UnfilterableFloatTexture => Format == TextureFormat.Depth24PlusStencil8 ? $"it loads a float format, not {Format}" : null,
            // A filterable float binding: WebGPU refuses these formats there without an optional feature.
            _ when depth || Format is TextureFormat.Rgba32Float or TextureFormat.R32Float => $"it samples a filterable float format, not {Format}",
            _ => null,
        };
    }

    internal BindGroupEntryDesc Entry(uint binding) =>
        View.IsValid ? BindGroupEntryDesc.ForTextureView(binding, View) : BindGroupEntryDesc.ForTexture(binding, Texture);
}
