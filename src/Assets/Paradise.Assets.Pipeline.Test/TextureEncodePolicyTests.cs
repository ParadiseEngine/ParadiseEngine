using System.Text.Json.Nodes;

using Paradise.Assets.Project;

namespace Paradise.Assets.Pipeline.Test;

public class TextureEncodePolicyTests
{
    /// <summary>Colour is encoded sRGB, so its mipmaps are filtered in linear light; everything else is linear data.
    /// Godot's linear retag is the GLB workflows' business, not the encode's (#349).</summary>
    [Test]
    [Arguments(TextureEncodingPreset.UastcColorSrgb, false, "--format R8G8B8A8_SRGB --assign-tf srgb")]
    [Arguments(TextureEncodingPreset.UastcColorLinear, false, "--format R8G8B8A8_UNORM --assign-tf linear")]
    [Arguments(TextureEncodingPreset.UastcDataLinear, false, "--format R8G8B8A8_UNORM --assign-tf linear")]
    [Arguments(TextureEncodingPreset.UastcNormalLinear, true, "--format R8G8B8A8_UNORM --assign-tf linear")]
    public async Task colour_is_encoded_srgb_data_linear_and_only_normals_use_normal_mode(TextureEncodingPreset preset, bool normalMode, string colourSpace)
    {
        var arguments = TextureEncodePolicy.CreateArguments(preset, "cooked images/out.ktx2", "source images/in.png", TextureQuality.Full);

        await Assert.That(arguments).Contains(colourSpace);
        await Assert.That(arguments).Contains("--encode uastc");
        await Assert.That(arguments).Contains("--generate-mipmap");
        await Assert.That(arguments).Contains("--uastc-quality 2");
        await Assert.That(arguments).Contains("--zstd 10");
        await Assert.That(arguments.Contains("--normal-mode", StringComparison.Ordinal)).IsEqualTo(normalMode);
        // KTX v5 requires both quoted paths, with input before output.
        await Assert.That(arguments.EndsWith(" \"source images/in.png\" \"cooked images/out.ktx2\"", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task fast_quality_is_a_different_argv()
    {
        var full = TextureEncodePolicy.CreateArguments(TextureEncodingPreset.UastcColorSrgb, "o", "i", TextureQuality.Full);
        var fast = TextureEncodePolicy.CreateArguments(TextureEncodingPreset.UastcColorSrgb, "o", "i", TextureQuality.Fast);

        await Assert.That(fast).Contains("--uastc-quality 0");
        // Iteration trades a few percent of size for encode time; shipping keeps level 10.
        await Assert.That(fast).Contains("--zstd 3");
        await Assert.That(full).Contains("--zstd 10");
        await Assert.That(fast).IsNotEqualTo(full);
    }

    [Test]
    [Arguments("Wall_NormalMap", TextureEncodingPreset.UastcNormalLinear)]
    [Arguments("wall-normal", TextureEncodingPreset.UastcNormalLinear)]
    [Arguments("WallNormal", TextureEncodingPreset.UastcNormalLinear)]
    [Arguments("Rock_AO", TextureEncodingPreset.UastcDataLinear)]
    [Arguments("Rock_ao_2k", TextureEncodingPreset.UastcDataLinear)]
    [Arguments("Steel_Roughness", TextureEncodingPreset.UastcDataLinear)]
    [Arguments("Cloth_Mask", TextureEncodingPreset.UastcColorLinear)]
    [Arguments("Chaos_Albedo", TextureEncodingPreset.UastcColorSrgb)]
    [Arguments("Damask", TextureEncodingPreset.UastcColorSrgb)]
    [Arguments("Abnormal", TextureEncodingPreset.UastcColorSrgb)]
    [Arguments("Aorta", TextureEncodingPreset.UastcColorSrgb)]
    [Arguments("", TextureEncodingPreset.UastcColorSrgb)]
    public async Task the_preset_matches_whole_name_tokens_not_substrings(string name, TextureEncodingPreset expected)
    {
        await Assert.That(TextureEncodePolicy.PresetFromImageName(name)).IsEqualTo(expected);
        await Assert.That(TextureEncodePolicy.PresetFromImageName(new JsonObject { ["name"] = name })).IsEqualTo(expected);
    }

    [Test]
    public async Task material_slots_decide_the_preset_and_the_more_specific_slot_wins()
    {
        var gltf = new JsonObject
        {
            ["images"] = new JsonArray(new JsonObject { ["name"] = "a" }, new JsonObject { ["name"] = "b" }, new JsonObject { ["name"] = "c" }),
            ["textures"] = new JsonArray(new JsonObject { ["source"] = 0 }, new JsonObject { ["source"] = 1 }, new JsonObject { ["source"] = 2 }),
            ["materials"] = new JsonArray(
                new JsonObject
                {
                    ["pbrMetallicRoughness"] = new JsonObject { ["baseColorTexture"] = new JsonObject { ["index"] = 0 }, ["metallicRoughnessTexture"] = new JsonObject { ["index"] = 1 } },
                    ["normalTexture"] = new JsonObject { ["index"] = 2 },
                },
                // The same image bound as base colour elsewhere keeps the data preset.
                new JsonObject { ["pbrMetallicRoughness"] = new JsonObject { ["baseColorTexture"] = new JsonObject { ["index"] = 1 } } }),
        };

        var presets = TextureEncodePolicy.MaterialPresets(gltf);

        await Assert.That(presets[0]).IsEqualTo(TextureEncodingPreset.UastcColorSrgb);
        await Assert.That(presets[1]).IsEqualTo(TextureEncodingPreset.UastcDataLinear);
        await Assert.That(presets[2]).IsEqualTo(TextureEncodingPreset.UastcNormalLinear);
    }

    [Test]
    public async Task an_extensions_colour_keeps_srgb_with_its_factor_in_its_own_alpha_and_a_separate_factor_is_data()
    {
        static JsonObject Texture(int index) => new() { ["index"] = index };
        var gltf = new JsonObject
        {
            ["images"] = new JsonArray([.. Enumerable.Range(0, 7).Select(i => (JsonNode)new JsonObject { ["name"] = $"image{i}" })]),
            ["textures"] = new JsonArray([.. Enumerable.Range(0, 7).Select(i => (JsonNode)new JsonObject { ["source"] = i })]),
            ["materials"] = new JsonArray(new JsonObject
            {
                ["extensions"] = new JsonObject
                {
                    ["KHR_materials_sheen"] = new JsonObject { ["sheenColorTexture"] = Texture(0), ["sheenRoughnessTexture"] = Texture(0) },
                    ["KHR_materials_specular"] = new JsonObject { ["specularColorTexture"] = Texture(1), ["specularTexture"] = Texture(2) },
                    ["KHR_materials_clearcoat"] = new JsonObject { ["clearcoatTexture"] = Texture(3), ["clearcoatNormalTexture"] = Texture(4) },
                    ["KHR_materials_diffuse_transmission"] = new JsonObject
                    {
                        ["diffuseTransmissionColorTexture"] = Texture(5), ["diffuseTransmissionTexture"] = Texture(6),
                    },
                },
            }),
        };

        var presets = TextureEncodePolicy.MaterialPresets(gltf);

        await Assert.That(presets[0]).IsEqualTo(TextureEncodingPreset.UastcColorSrgb);
        await Assert.That(presets[1]).IsEqualTo(TextureEncodingPreset.UastcColorSrgb);
        await Assert.That(presets[2]).IsEqualTo(TextureEncodingPreset.UastcDataLinear);
        await Assert.That(presets[3]).IsEqualTo(TextureEncodingPreset.UastcDataLinear);
        await Assert.That(presets[4]).IsEqualTo(TextureEncodingPreset.UastcNormalLinear);
        await Assert.That(presets[5]).IsEqualTo(TextureEncodingPreset.UastcColorSrgb);
        await Assert.That(presets[6]).IsEqualTo(TextureEncodingPreset.UastcDataLinear);
    }
}
