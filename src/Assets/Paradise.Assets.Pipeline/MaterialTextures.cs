using Paradise.Assets.Documents;

using Zio;

namespace Paradise.Assets.Pipeline;

/// <summary>The preset each texture needs for the slots material documents bind it to, by the texture's identity.</summary>
/// <remarks>
/// A slot says what an image holds, where a name such as <c>crate_2.jpg</c> says nothing. A texture bound to
/// several slots gets the preset <see cref="TextureEncodePolicy.Merge"/> keeps, as an image in a GLB does.
/// Not synchronized: refresh it before imports share it.
/// </remarks>
internal sealed class MaterialTextures
{
    private static readonly Dictionary<string, TextureEncodingPreset> s_slots = new(StringComparer.Ordinal)
    {
        ["BaseColorTexture"] = TextureEncodingPreset.UastcColorSrgb,
        ["MetallicRoughnessTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["NormalTexture"] = TextureEncodingPreset.UastcNormalLinear,
        ["OcclusionTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["EmissiveTexture"] = TextureEncodingPreset.UastcColorSrgb,
        ["ClearcoatTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["ClearcoatRoughnessTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["ClearcoatNormalTexture"] = TextureEncodingPreset.UastcNormalLinear,
        ["SheenColorTexture"] = TextureEncodingPreset.UastcColorSrgb,
        ["SheenRoughnessTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["AnisotropyTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["SpecularColorTexture"] = TextureEncodingPreset.UastcColorSrgb,
        ["SpecularTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["IridescenceTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["IridescenceThicknessTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["TransmissionTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["DiffuseTransmissionColorTexture"] = TextureEncodingPreset.UastcColorSrgb,
        ["DiffuseTransmissionTexture"] = TextureEncodingPreset.UastcDataLinear,
        ["DetailColorTexture"] = TextureEncodingPreset.UastcColorSrgb,
        ["DetailNormalTexture"] = TextureEncodingPreset.UastcNormalLinear,
        ["HeightTexture"] = TextureEncodingPreset.UastcDataLinear,
    };

    /// <summary>Factors read from alpha, by the colour slot whose image may hold them: that image stays sRGB, whose alpha is linear all the same.</summary>
    private static readonly Dictionary<string, string> s_colorOfAlpha = new(StringComparer.Ordinal)
    {
        ["SheenRoughnessTexture"] = "SheenColorTexture",
        ["SpecularTexture"] = "SpecularColorTexture",
        ["DiffuseTransmissionTexture"] = "DiffuseTransmissionColorTexture",
    };

    private readonly Dictionary<UPath, Dictionary<Guid, TextureEncodingPreset>> _byMaterial = [];
    private Dictionary<Guid, TextureEncodingPreset> _presets = [];

    private MaterialTextures()
    {
    }

    /// <summary>The preset a material slot needs, or null for a key that is no texture slot.</summary>
    public static TexturePreset? PresetOfSlot(string key) =>
        s_slots.TryGetValue(key, out var preset) ? KtxTextureEncoder.FromKtxPreset(preset) : null;

    /// <summary>Reads every material the index holds.</summary>
    public static MaterialTextures Scan(IFileSystem fileSystem, AssetIndex sources) =>
        Read(fileSystem, sources.Files.Where(path => IsMaterial(sources, path)));

    /// <summary>Reads only the given materials.</summary>
    public static MaterialTextures Read(IFileSystem fileSystem, IEnumerable<UPath> materials)
    {
        var textures = new MaterialTextures();
        foreach (var path in materials) textures._byMaterial[path] = Bindings(fileSystem, path);
        textures._presets = textures.Merged();
        return textures;
    }

    /// <summary>The preset the binding materials need, or null when none binds the texture.</summary>
    public TexturePreset? PresetOf(Guid texture) =>
        _presets.TryGetValue(texture, out var preset) ? KtxTextureEncoder.FromKtxPreset(preset) : null;

    /// <summary>Reads the changed materials again and returns the textures whose preset that changed.</summary>
    public IReadOnlyCollection<Guid> Refresh(IFileSystem fileSystem, AssetIndex sources, IEnumerable<UPath> changed)
    {
        var materials = changed.Where(MaterialDocument.IsMaterialPath).ToList();
        if (materials.Count == 0) return [];

        foreach (var path in materials)
        {
            if (IsMaterial(sources, path)) _byMaterial[path] = Bindings(fileSystem, path);
            else _byMaterial.Remove(path);
        }

        var before = _presets;
        _presets = Merged();
        return [.. before.Except(_presets).Concat(_presets.Except(before)).Select(entry => entry.Key).Distinct()];
    }

    private static bool IsMaterial(AssetIndex sources, UPath path) =>
        MaterialDocument.IsMaterialPath(path) && sources.Contains(path) && !sources.IsIgnored(path);

    private Dictionary<Guid, TextureEncodingPreset> Merged()
    {
        var presets = new Dictionary<Guid, TextureEncodingPreset>();
        foreach (var bindings in _byMaterial.Values)
        {
            foreach (var (texture, preset) in bindings) Bind(presets, texture, preset);
        }

        return presets;
    }

    private static Dictionary<Guid, TextureEncodingPreset> Bindings(IFileSystem fileSystem, UPath path)
    {
        var presets = new Dictionary<Guid, TextureEncodingPreset>();
        Dictionary<string, Guid> bound;
        try
        {
            bound = MaterialDocument.References(MaterialDocument.Load(fileSystem, path))
                .ToDictionary(found => found.Key, found => found.Reference.Guid, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is FormatException or IOException or UnauthorizedAccessException)
        {
            return presets;   // verify's and the material build's error to name
        }

        foreach (var (key, texture) in bound)
        {
            if (!s_slots.TryGetValue(key, out var preset)) continue;
            if (s_colorOfAlpha.TryGetValue(key, out var color) && bound.TryGetValue(color, out var shared) && shared == texture) continue;
            Bind(presets, texture, preset);
        }

        return presets;
    }

    private static void Bind(Dictionary<Guid, TextureEncodingPreset> presets, Guid texture, TextureEncodingPreset preset) =>
        presets[texture] = presets.TryGetValue(texture, out var existing) ? TextureEncodePolicy.Merge(existing, preset) : preset;
}
