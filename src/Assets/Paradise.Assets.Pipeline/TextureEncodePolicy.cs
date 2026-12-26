using System.Text.Json.Nodes;

using Paradise.Assets.Project;

namespace Paradise.Assets.Pipeline;

/// <summary>Selects UASTC texture encoding with Zstd supercompression.</summary>
/// <remarks>UASTC preserves detailed and saturated source colors when transcoded to BC7; ETC1S visibly degrades them.</remarks>
public enum TextureEncodingPreset
{
    /// <summary>Base colour, emissive.</summary>
    UastcColorSrgb,

    /// <summary>Linear colour: masks, height, displacement.</summary>
    UastcColorLinear,

    /// <summary>Packed data: metallic, roughness, occlusion.</summary>
    UastcDataLinear,

    UastcNormalLinear,
}

/// <summary>Selects texture presets from material slots or image names and builds <c>ktx create</c> arguments.</summary>
/// <remarks>
/// Pure functions over strings and glTF JSON, without tool or filesystem access.
/// Colour is encoded as sRGB, so <c>ktx</c> filters its mipmaps in linear light: tagged linear, it averaged the
/// encoded values, and distant mips came out darker (a black-and-white texel pair to 128 rather than 188).
/// Godot's double sRGB decode is worked around where Godot reads the texture, by retagging the GLB forms
/// (<see cref="GlbTextureWorkflows"/>), not here: the runtime takes sRGB from the material slot either way.
/// </remarks>
public static class TextureEncodePolicy
{
    /// <summary>Builds KTX v5 arguments for UASTC encoding with Zstandard supercompression.</summary>
    /// <remarks>
    /// KTX2 output and top-left origin are implicit. The format and input transfer function
    /// are explicit, and positional paths are input then output despite this API's parameter order.
    /// <see cref="TextureQuality.Fast"/> uses UASTC quality 0 and Zstandard level 3 for iteration
    /// rather than shipping; full quality uses 2 and 10. Measured with ktx 5.0.0-rc2 on 12 cores,
    /// encoding in parallel as the build does: level 3 cut fast encodes by 5–9% for 2–4% larger
    /// files, which a dev tree does not ship. <c>--threads 1</c> per process gained nothing, so
    /// ktx keeps its own threading.
    /// </remarks>
    public static string CreateArguments(TextureEncodingPreset preset, string outputPath, string sourcePath, TextureQuality quality)
    {
        ArgumentNullException.ThrowIfNull(outputPath);
        ArgumentNullException.ThrowIfNull(sourcePath);

        var colour = preset == TextureEncodingPreset.UastcColorSrgb;
        var arguments = new List<string>
        {
            "create", "--generate-mipmap",
            "--format", colour ? "R8G8B8A8_SRGB" : "R8G8B8A8_UNORM",
            "--assign-tf", colour ? "srgb" : "linear",
        };

        if (preset == TextureEncodingPreset.UastcNormalLinear) arguments.Add("--normal-mode");

        var fast = quality == TextureQuality.Fast;
        arguments.AddRange(["--encode", "uastc", "--uastc-quality", fast ? "0" : "2", "--zstd", fast ? "3" : "10"]);
        arguments.Add(ProcessTools.QuoteArgument(sourcePath));
        arguments.Add(ProcessTools.QuoteArgument(outputPath));
        return string.Join(" ", arguments);
    }

    /// <summary>Arguments that decode an image to an uncompressed level: tagged linear, so that no channel is converted.</summary>
    internal static string DecodeArguments(string outputPath, string sourcePath) => string.Join(" ",
        "create", "--format", "R8G8B8A8_UNORM", "--assign-tf", "linear",
        ProcessTools.QuoteArgument(sourcePath), ProcessTools.QuoteArgument(outputPath));

    /// <summary>The preset each image gets from the material slots that bind it; an image bound to nothing is absent, and the caller falls back to its name.</summary>
    public static Dictionary<int, TextureEncodingPreset> MaterialPresets(JsonObject gltf)
    {
        ArgumentNullException.ThrowIfNull(gltf);

        var presets = new Dictionary<int, TextureEncodingPreset>();
        if (gltf["materials"] is not JsonArray materials
            || gltf["textures"] is not JsonArray textures
            || gltf["images"] is not JsonArray images)
        {
            return presets;
        }

        foreach (var material in materials.OfType<JsonObject>())
        {
            var pbr = material["pbrMetallicRoughness"] as JsonObject;
            Bind(pbr?["baseColorTexture"], TextureEncodingPreset.UastcColorSrgb);
            Bind(material["emissiveTexture"], TextureEncodingPreset.UastcColorSrgb);
            Bind(pbr?["metallicRoughnessTexture"], TextureEncodingPreset.UastcDataLinear);
            Bind(material["normalTexture"], TextureEncodingPreset.UastcNormalLinear);
            Bind(material["occlusionTexture"], TextureEncodingPreset.UastcDataLinear);

            var extensions = material["extensions"] as JsonObject;
            var clearcoat = extensions?["KHR_materials_clearcoat"];
            Bind(clearcoat?["clearcoatTexture"], TextureEncodingPreset.UastcDataLinear);
            Bind(clearcoat?["clearcoatRoughnessTexture"], TextureEncodingPreset.UastcDataLinear);
            Bind(clearcoat?["clearcoatNormalTexture"], TextureEncodingPreset.UastcNormalLinear);
            var sheen = extensions?["KHR_materials_sheen"];
            BindColorAndAlpha(sheen?["sheenColorTexture"], sheen?["sheenRoughnessTexture"]);
            var specular = extensions?["KHR_materials_specular"];
            BindColorAndAlpha(specular?["specularColorTexture"], specular?["specularTexture"]);
            Bind(extensions?["KHR_materials_anisotropy"]?["anisotropyTexture"], TextureEncodingPreset.UastcDataLinear);
            var iridescence = extensions?["KHR_materials_iridescence"];
            Bind(iridescence?["iridescenceTexture"], TextureEncodingPreset.UastcDataLinear);
            Bind(iridescence?["iridescenceThicknessTexture"], TextureEncodingPreset.UastcDataLinear);
            Bind(extensions?["KHR_materials_transmission"]?["transmissionTexture"], TextureEncodingPreset.UastcDataLinear);
            var diffuseTransmission = extensions?["KHR_materials_diffuse_transmission"];
            BindColorAndAlpha(diffuseTransmission?["diffuseTransmissionColorTexture"], diffuseTransmission?["diffuseTransmissionTexture"]);
        }

        return presets;

        // A factor in the alpha of the colour's own image leaves it sRGB, whose alpha is linear all the same.
        void BindColorAndAlpha(JsonNode? color, JsonNode? alpha)
        {
            Bind(color, TextureEncodingPreset.UastcColorSrgb);
            if (color is null || ImageOf(color) != ImageOf(alpha)) Bind(alpha, TextureEncodingPreset.UastcDataLinear);
        }

        void Bind(JsonNode? textureInfo, TextureEncodingPreset preset)
        {
            if (ImageOf(textureInfo) is { } image) presets[image] = presets.TryGetValue(image, out var existing) ? Merge(existing, preset) : preset;
        }

        int? ImageOf(JsonNode? textureInfo)
        {
            var textureIndex = textureInfo?["index"]?.GetValue<int>();
            if (textureIndex is not { } t || t < 0 || t >= textures.Count || textures[t] is not JsonObject texture) return null;

            var imageIndex = texture["source"]?.GetValue<int>();
            return imageIndex is { } i && i >= 0 && i < images.Count ? i : null;
        }
    }

    /// <summary>One image bound to two slots keeps the more specific preset: normal over data over linear colour over sRGB.</summary>
    internal static TextureEncodingPreset Merge(TextureEncodingPreset existing, TextureEncodingPreset next)
    {
        if (existing == TextureEncodingPreset.UastcNormalLinear || next == TextureEncodingPreset.UastcNormalLinear) return TextureEncodingPreset.UastcNormalLinear;
        if (existing == TextureEncodingPreset.UastcDataLinear || next == TextureEncodingPreset.UastcDataLinear) return TextureEncodingPreset.UastcDataLinear;
        if (existing == TextureEncodingPreset.UastcColorLinear || next == TextureEncodingPreset.UastcColorLinear) return TextureEncodingPreset.UastcColorLinear;
        return TextureEncodingPreset.UastcColorSrgb;
    }

    public static TextureEncodingPreset PresetFromImageName(JsonObject image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return PresetFromImageName(image["name"]?.GetValue<string>() ?? "");
    }

    /// <summary>
    /// Matches whole name tokens only: a substring rule made <c>Damask</c> a mask and
    /// <c>Chaos_Albedo</c> an AO map, encoding colour as linear data with no error.
    /// </summary>
    public static TextureEncodingPreset PresetFromImageName(string imageName)
    {
        ArgumentNullException.ThrowIfNull(imageName);

        var tokens = new HashSet<string>(NameTokens(imageName), StringComparer.OrdinalIgnoreCase);
        if (tokens.Overlaps(["Normal", "NormalMap", "Bump"])) return TextureEncodingPreset.UastcNormalLinear;
        if (tokens.Overlaps(["Metallic", "Metalness", "Roughness", "Gloss", "Occlusion", "AO"])) return TextureEncodingPreset.UastcDataLinear;
        if (tokens.Overlaps(["Mask", "Height", "Displacement"])) return TextureEncodingPreset.UastcColorLinear;
        return TextureEncodingPreset.UastcColorSrgb;
    }

    /// <summary>Splits on separators and on lower→upper case boundaries: <c>Wall_NormalMap</c> → Wall, NormalMap, Normal, Map.</summary>
    internal static IEnumerable<string> NameTokens(string imageName)
    {
        foreach (var segment in imageName.Split(['_', '-', ' ', '.', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            yield return segment;

            var start = 0;
            for (var i = 1; i < segment.Length; i++)
            {
                var boundary = char.IsUpper(segment[i]) && !char.IsUpper(segment[i - 1])
                    || char.IsDigit(segment[i]) != char.IsDigit(segment[i - 1]);
                if (!boundary) continue;

                if (i > start) yield return segment.Substring(start, i - start);
                start = i;
            }

            if (start > 0 && start < segment.Length) yield return segment.Substring(start);
        }
    }
}
