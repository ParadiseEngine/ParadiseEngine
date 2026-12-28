using System.Numerics;
using System.Text.Json.Nodes;

using Paradise.Assets.Documents;
using Paradise.Assets.Gltf.Test;
using Paradise.Assets.Project;
using Paradise.Authoring;
using Paradise.Export.Serialization;
using Paradise.Rendering.Pbr;
using Paradise.Runtime.Pbr;

using Zio;
using Zio.FileSystems;

namespace Paradise.Assets.Pipeline.Test;

/// <summary>A glTF material's texture transforms and material extensions reach the renderer's description through the
/// material document: extracted, built, read as the runtime reads it, and mapped (#571).</summary>
public class MaterialExtensionsTests
{
    private static readonly AssetProjectLayout s_layout = new("/game");
    private const string Glb = "/game/assets/models/crate.glb";
    private static readonly byte[] s_png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private const string Schema = """
        {"version":3,"components":[
          {"id":"edee8bd8-9321-47db-819d-9bdadf010be4","type":"Game.StaticMesh","displayName":"Mesh","fields":[{"name":"Mesh","type":"string","authoredBy":"mesh"}]}
        ]}
        """;

    private static JsonObject Transformed(int texture, double offset, JsonObject? info = null)
    {
        info ??= new JsonObject();
        info["index"] = texture;
        info["extensions"] = new JsonObject
        {
            ["KHR_texture_transform"] = new JsonObject
            {
                ["offset"] = new JsonArray { offset, offset + 0.5 },
                ["scale"] = new JsonArray { 2.0, 4.0 },
                ["rotation"] = offset * 2,
            },
        };
        return info;
    }

    private static PbrUvTransform Expected(float offset) => new(new Vector2(offset, offset + 0.5f), new Vector2(2f, 4f), offset * 2);

    /// <summary>"lacquer": every extension and a transform on every texture, or, re-exported without them, none; "plain":
    /// none of them.</summary>
    private static byte[] LacquerGlb(bool extended = true)
    {
        var b = new GlbTestBuilder();
        var texture = b.AddTexture(source: b.AddImage(s_png, "image/png"));
        b.AddMaterial(extended ? Lacquer(texture) : new JsonObject
        {
            ["name"] = "lacquer",
            ["pbrMetallicRoughness"] = new JsonObject { ["baseColorTexture"] = new JsonObject { ["index"] = texture } },
            ["normalTexture"] = new JsonObject { ["index"] = texture, ["scale"] = 0.5 },
        });
        b.AddMaterial(new JsonObject { ["name"] = "plain", ["pbrMetallicRoughness"] = new JsonObject { ["metallicFactor"] = 0.5 } });
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, material: 0), GlbTestBuilder.Primitive(position, material: 1));
        b.SetSceneRoots(b.AddNode(mesh: mesh, name: "Crate"));
        return b.Build();
    }

    private static JsonObject Lacquer(int texture) => new()
    {
        ["name"] = "lacquer",
        ["pbrMetallicRoughness"] = new JsonObject
        {
            ["baseColorTexture"] = Transformed(texture, 0.125),
            ["metallicRoughnessTexture"] = Transformed(texture, 0.25),
        },
        ["normalTexture"] = Transformed(texture, 0.375, new JsonObject { ["scale"] = 0.5 }),
        ["occlusionTexture"] = Transformed(texture, 0.5, new JsonObject { ["strength"] = 0.75 }),
        ["emissiveTexture"] = Transformed(texture, 0.625),
        ["alphaMode"] = "MASK",
        ["alphaCutoff"] = 0.35,
        ["extensions"] = new JsonObject
        {
            ["KHR_materials_transmission"] = new JsonObject { ["transmissionFactor"] = 0.3 },
            ["KHR_materials_clearcoat"] = new JsonObject
            {
                ["clearcoatFactor"] = 0.7,
                ["clearcoatRoughnessFactor"] = 0.15,
                ["clearcoatNormalTexture"] = new JsonObject { ["index"] = texture, ["scale"] = 0.65 },
            },
            ["KHR_materials_sheen"] = new JsonObject { ["sheenColorFactor"] = new JsonArray { 0.2, 0.3, 0.4 }, ["sheenRoughnessFactor"] = 0.45 },
            ["KHR_materials_anisotropy"] = new JsonObject { ["anisotropyStrength"] = 0.55, ["anisotropyRotation"] = 1.1 },
            ["KHR_materials_specular"] = new JsonObject { ["specularFactor"] = 0.35, ["specularColorFactor"] = new JsonArray { 0.9, 0.85, 0.8 } },
            ["KHR_materials_ior"] = new JsonObject { ["ior"] = 1.45 },
            ["KHR_materials_iridescence"] = new JsonObject
            {
                ["iridescenceFactor"] = 0.25,
                ["iridescenceIor"] = 1.6,
                ["iridescenceThicknessMinimum"] = 150.0,
                ["iridescenceThicknessMaximum"] = 450.0,
            },
            ["KHR_materials_diffuse_transmission"] = new JsonObject
            {
                ["diffuseTransmissionFactor"] = 0.6, ["diffuseTransmissionColorFactor"] = new JsonArray { 0.2, 0.9, 0.4 },
            },
        },
    };

    private static MemoryFileSystem Project()
    {
        var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.CreateDirectory("/game/.editor");
        fileSystem.WriteAllText("/game/.editor/authoring-schema.json", Schema);
        fileSystem.WriteAllBytes(Glb, LacquerGlb());
        ProjectVerifierTests.Mint(fileSystem, Glb);
        return fileSystem;
    }

    private static PbrMaterialDesc Built(IFileSystem fileSystem, string name) =>
        PbrMaterialDocument.Describe(ExportDocumentReader.ReadMaterial(fileSystem.ReadAllText($"/game/build/models/crate.{name}.material")));

    [Test]
    public async Task every_extensions_factors_and_every_texture_transform_arrive_in_the_description()
    {
        using var fileSystem = Project();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        await Assert.That(new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run().Errors).IsEmpty();

        var lacquer = Built(fileSystem, "lacquer");
        await Assert.That(lacquer.BaseColorUvTransform).IsEqualTo(Expected(0.125f));
        await Assert.That(lacquer.MetallicRoughnessUvTransform).IsEqualTo(Expected(0.25f));
        await Assert.That(lacquer.NormalUvTransform).IsEqualTo(Expected(0.375f));
        await Assert.That(lacquer.OcclusionUvTransform).IsEqualTo(Expected(0.5f));
        await Assert.That(lacquer.EmissiveUvTransform).IsEqualTo(Expected(0.625f));
        await Assert.That(lacquer.NormalScale).IsEqualTo(0.5f);
        await Assert.That(lacquer.OcclusionStrength).IsEqualTo(0.75f);
        await Assert.That(lacquer.AlphaMode).IsEqualTo(PbrAlphaMode.Mask);
        await Assert.That(lacquer.AlphaCutoff).IsEqualTo(0.35f);
        await Assert.That(lacquer.TransmissionFactor).IsEqualTo(0.3f);
        await Assert.That(lacquer.Clearcoat).IsEqualTo(new PbrClearcoat { Factor = 0.7f, RoughnessFactor = 0.15f, NormalScale = 0.65f });
        await Assert.That(lacquer.Sheen).IsEqualTo(new PbrSheen { ColorFactor = new Vector3(0.2f, 0.3f, 0.4f), RoughnessFactor = 0.45f });
        await Assert.That(lacquer.Anisotropy).IsEqualTo(new PbrAnisotropy { Strength = 0.55f, Rotation = 1.1f });
        await Assert.That(lacquer.Specular).IsEqualTo(new PbrSpecular { Factor = 0.35f, ColorFactor = new Vector3(0.9f, 0.85f, 0.8f) });
        await Assert.That(lacquer.Ior).IsEqualTo(1.45f);
        await Assert.That(lacquer.Iridescence).IsEqualTo(new PbrIridescence { Factor = 0.25f, Ior = 1.6f, ThicknessMinimum = 150f, ThicknessMaximum = 450f });
        await Assert.That(lacquer.DiffuseTransmission).IsEqualTo(new PbrDiffuseTransmission { Factor = 0.6f, ColorFactor = new Vector3(0.2f, 0.9f, 0.4f) });
        await Assert.That(lacquer.Extensions).IsEqualTo(PbrMaterialExtensions.Clearcoat | PbrMaterialExtensions.Sheen
            | PbrMaterialExtensions.Anisotropy | PbrMaterialExtensions.Specular | PbrMaterialExtensions.Ior | PbrMaterialExtensions.Iridescence
            | PbrMaterialExtensions.DiffuseTransmission);

        var plain = Built(fileSystem, "plain");
        await Assert.That(plain.Extensions).IsEqualTo(PbrMaterialExtensions.None);
        await Assert.That(plain.MetallicFactor).IsEqualTo(0.5f);
        foreach (var transform in new[]
        {
            plain.BaseColorUvTransform, plain.MetallicRoughnessUvTransform, plain.NormalUvTransform, plain.OcclusionUvTransform, plain.EmissiveUvTransform,
        })
            await Assert.That(transform).IsEqualTo(PbrUvTransform.Identity);
    }

    /// <summary>A re-export that drops the extensions and the transforms drops their keys from an unedited document, which
    /// then stands as extracted: kept, they would still describe the material, and read as an edit on the next run.</summary>
    [Test]
    public async Task a_re_export_without_them_removes_their_keys_and_the_document_stays_unedited()
    {
        using var fileSystem = Project();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        const string lacquer = "/game/assets/models/crate.lacquer.material";
        await Assert.That(MaterialDocument.Load(fileSystem, lacquer).Value("ClearcoatFactor")).IsEqualTo(0.7);

        fileSystem.WriteAllBytes(Glb, LacquerGlb(extended: false));
        var reExtracted = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(reExtracted.Errors).IsEmpty();
        await Assert.That(reExtracted.Written.Select(w => w.Path)).Contains("models/crate.lacquer.material");
        var keys = MaterialDocument.Load(fileSystem, lacquer).Select(entry => entry.Key).ToArray();
        foreach (var removed in new[]
        {
            "ClearcoatFactor", "SheenColorFactor", "Ior", "IridescenceFactor", "DiffuseTransmissionFactor", "DiffuseTransmissionColorFactor",
            "NormalUvOffset", "EmissiveUvRotation",
        })
            await Assert.That(keys).DoesNotContain(removed);
        await Assert.That(MaterialDocument.Load(fileSystem, lacquer).Value("BaseColorUvRotation")).IsEqualTo(0.0);

        var again = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(again.Errors).IsEmpty();
        await Assert.That(again.Written.Select(w => w.Path)).DoesNotContain("models/crate.lacquer.material");
        await Assert.That(again.Kept.Where(k => k.Contains("lacquer", StringComparison.Ordinal))).IsEmpty();
        await Assert.That(again.Warnings.Where(w => w.Contains("lacquer", StringComparison.Ordinal))).IsEmpty();
    }

    /// <summary>A flat 2x2 image whose four channels name it.</summary>
    private static byte[] Png(int seed, int size = 2) => PngImage.Write(new DecodedImage(size, size,
        [.. Enumerable.Range(0, size * size).SelectMany(_ => new[] { (byte)(seed * 10), (byte)(seed * 10 + 1), (byte)(seed * 10 + 2), (byte)(seed * 10 + 3) })]));

    /// <summary>"glazed": every extension texture, each an image of its own but the sheen's two, which are one, each with a
    /// transform; the specular colour is absent, and the iridescence thickness's transform is not its partner's. The diffuse
    /// transmission's colour and factor are two images under one transform.</summary>
    private static byte[] GlazedGlb()
    {
        var b = new GlbTestBuilder();
        var textures = Enumerable.Range(0, 11).Select(i => b.AddTexture(source: b.AddImage(Png(i + 1, i == 1 ? 1 : 2), "image/png"))).ToArray();
        b.AddMaterial(new JsonObject
        {
            ["name"] = "glazed",
            ["extensions"] = new JsonObject
            {
                ["KHR_materials_clearcoat"] = new JsonObject
                {
                    ["clearcoatFactor"] = 1.0,
                    ["clearcoatTexture"] = Transformed(textures[0], 0.0625),
                    ["clearcoatRoughnessTexture"] = Transformed(textures[1], 0.0625),
                    ["clearcoatNormalTexture"] = Transformed(textures[2], 0.125),
                },
                ["KHR_materials_sheen"] = new JsonObject { ["sheenColorTexture"] = Transformed(textures[3], 0.1875), ["sheenRoughnessTexture"] = Transformed(textures[3], 0.1875) },
                ["KHR_materials_anisotropy"] = new JsonObject { ["anisotropyTexture"] = Transformed(textures[4], 0.25) },
                ["KHR_materials_specular"] = new JsonObject { ["specularTexture"] = Transformed(textures[5], 0.3125) },
                ["KHR_materials_iridescence"] = new JsonObject { ["iridescenceTexture"] = Transformed(textures[6], 0.375), ["iridescenceThicknessTexture"] = Transformed(textures[7], 0.5) },
                ["KHR_materials_transmission"] = new JsonObject { ["transmissionFactor"] = 0.5, ["transmissionTexture"] = Transformed(textures[8], 0.4375) },
                ["KHR_materials_diffuse_transmission"] = new JsonObject
                {
                    ["diffuseTransmissionFactor"] = 0.8,
                    ["diffuseTransmissionColorTexture"] = Transformed(textures[9], 0.5625),
                    ["diffuseTransmissionTexture"] = Transformed(textures[10], 0.5625),
                },
            },
        });
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        b.SetSceneRoots(b.AddNode(mesh: b.AddMesh(GlbTestBuilder.Primitive(position, material: 0)), name: "Crate"));
        return b.Build();
    }

    private static MemoryFileSystem Glazed(out ExtractResult extracted)
    {
        var fileSystem = Project();
        fileSystem.WriteAllBytes(Glb, GlazedGlb());
        extracted = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        return fileSystem;
    }

    /// <summary>Every extension texture and its transform reach the description and the built document, a pair of images packed
    /// into one, a lone half beside white (#578).</summary>
    [Test]
    public async Task every_extension_texture_arrives_with_its_transform_and_pairs_arrive_packed()
    {
        using var fileSystem = Glazed(out var extracted);
        await Assert.That(extracted.Errors).IsEmpty();
        await Assert.That(extracted.Warnings.Single(static warning => warning.Contains("KHR_texture_transform", StringComparison.Ordinal)))
            .Contains("IridescenceThicknessTexture has a KHR_texture_transform of its own, but is packed into one texture with IridescenceTexture");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run().Errors).IsEmpty();

        var glazed = Built(fileSystem, "glazed");
        await Assert.That(glazed.Clearcoat!.UvTransform).IsEqualTo(Expected(0.0625f));
        await Assert.That(glazed.Clearcoat.NormalUvTransform).IsEqualTo(Expected(0.125f));
        await Assert.That(glazed.Sheen!.UvTransform).IsEqualTo(Expected(0.1875f));
        await Assert.That(glazed.Anisotropy!.UvTransform).IsEqualTo(Expected(0.25f));
        await Assert.That(glazed.Specular!.UvTransform).IsEqualTo(Expected(0.3125f));
        await Assert.That(glazed.Iridescence!.UvTransform).IsEqualTo(Expected(0.375f));
        await Assert.That(glazed.TransmissionUvTransform).IsEqualTo(Expected(0.4375f));
        await Assert.That(glazed.DiffuseTransmission).IsEqualTo(new PbrDiffuseTransmission { Factor = 0.8f, UvTransform = Expected(0.5625f) });
        await Assert.That(glazed.Detail).IsNull();
        await Assert.That(glazed.Height).IsNull();
        await Assert.That(glazed.Triplanar).IsNull();

        var document = ExportDocumentReader.ReadMaterial(fileSystem.ReadAllText("/game/build/models/crate.glazed.material"));
        await Assert.That(document.ClearcoatTexture).IsEqualTo("models/crate.glazed.clearcoat.packed.ktx2");
        await Assert.That(document.ClearcoatNormalTexture).IsEqualTo("models/crate_2.ktx2");
        await Assert.That(document.SheenColorTexture).IsEqualTo("models/crate_3.ktx2").Because("one image already holds both");
        await Assert.That(document.AnisotropyTexture).IsEqualTo("models/crate_4.ktx2");
        await Assert.That(document.SpecularColorTexture).IsEqualTo("models/crate.glazed.specular.packed.ktx2");
        await Assert.That(document.IridescenceTexture).IsEqualTo("models/crate.glazed.iridescence.packed.ktx2");
        await Assert.That(document.TransmissionTexture).IsEqualTo("models/crate_8.ktx2");
        await Assert.That(document.DiffuseTransmissionColorTexture).IsEqualTo("models/crate.glazed.diffusetransmission.packed.ktx2");
        var text = fileSystem.ReadAllText("/game/build/models/crate.glazed.material");
        foreach (var folded in new[]
        {
            "ClearcoatRoughnessTexture", "SheenRoughnessTexture", "SpecularTexture", "IridescenceThicknessTexture", "DiffuseTransmissionTexture",
        })
            await Assert.That(text).DoesNotContain(folded);

        // Red of image 1 and green of image 2, a smaller one, in a 2x2; white where glTF reads nothing.
        var (preset, coat) = BuildRunnerTests.ReadFake(fileSystem.ReadAllBytes("/game/build/" + document.ClearcoatTexture));
        await Assert.That(preset).IsEqualTo("Data");
        await Assert.That((coat.Width, coat.Height)).IsEqualTo((2, 2));
        await Assert.That(coat.Rgba[..4]).IsEquivalentTo(new byte[] { 10, 21, 255, 255 });
        await Assert.That(coat.Rgba[12..]).IsEquivalentTo(new byte[] { 10, 21, 255, 255 });
        // The specular factor alone is the alpha of a white, sRGB colour.
        var (specularPreset, specular) = BuildRunnerTests.ReadFake(fileSystem.ReadAllBytes("/game/build/" + document.SpecularColorTexture));
        await Assert.That(specularPreset).IsEqualTo("Color");
        await Assert.That(specular.Rgba[..4]).IsEquivalentTo(new byte[] { 255, 255, 255, 63 });
        // The diffuse transmission's colour from image 10 and its factor from the alpha of image 11.
        var (throughPreset, through) = BuildRunnerTests.ReadFake(fileSystem.ReadAllBytes("/game/build/" + document.DiffuseTransmissionColorTexture));
        await Assert.That(throughPreset).IsEqualTo("Color");
        await Assert.That(through.Rgba[..4]).IsEquivalentTo(new byte[] { 100, 101, 102, 113 });
    }

    [Test]
    public async Task an_edited_half_packs_again_and_an_unchanged_one_is_reused()
    {
        using var fileSystem = Glazed(out _);
        var encoder = new BuildRunnerTests.FakeEncoder();
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Errors).IsEmpty();
        var (encodes, decodes) = (encoder.Encodes, encoder.Decodes);
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Errors).IsEmpty();
        await Assert.That((encoder.Encodes, encoder.Decodes)).IsEqualTo((encodes, decodes));

        fileSystem.WriteAllBytes("/game/assets/models/crate_1.png", Png(20));
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Errors).IsEmpty();
        var (_, coat) = BuildRunnerTests.ReadFake(fileSystem.ReadAllBytes("/game/build/models/crate.glazed.clearcoat.packed.ktx2"));
        await Assert.That(coat.Rgba[..4]).IsEquivalentTo(new byte[] { 10, 201, 255, 255 });
        // The edited image itself, and the one pack that holds it: the others come from the cache.
        await Assert.That(encoder.Encodes).IsEqualTo(encodes + 2);
        await Assert.That(encoder.Decodes).IsEqualTo(decodes + 2);
    }

    /// <summary>A texture named after its material and map, the usual way, builds beside the pack made from it.</summary>
    [Test]
    public async Task a_texture_named_for_the_material_and_its_map_does_not_collide_with_the_pack()
    {
        using var fileSystem = Glazed(out _);
        const string glazed = "/game/assets/models/crate.glazed.material";
        const string texture = "/game/assets/models/crate.glazed.specular.png";
        fileSystem.WriteAllBytes(texture, Png(9));
        ProjectVerifierTests.Mint(fileSystem, texture);
        var guid = AssetSidecar.Load(fileSystem, texture, AssetImporters.All).Guid;
        var document = MaterialDocument.Rewrite(MaterialDocument.Load(fileSystem, glazed), reference =>
            reference.Path == "models/crate_5.png" ? new AssetReference(guid, "models/crate.glazed.specular.png") : reference);
        fileSystem.WriteAllBytes(glazed, CanonicalTomlWriter.WriteBytes(document!));

        await Assert.That(new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run().Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.glazed.specular.ktx2")).IsTrue();
        var (_, packed) = BuildRunnerTests.ReadFake(fileSystem.ReadAllBytes("/game/build/models/crate.glazed.specular.packed.ktx2"));
        await Assert.That(packed.Rgba[..4]).IsEquivalentTo(new byte[] { 255, 255, 255, 93 });
    }

    /// <summary>The features glTF has no words for are the document's own: a re-export keeps them.</summary>
    [Test]
    public async Task detail_height_and_triplanar_data_authored_in_the_document_arrive_and_survive_a_re_export()
    {
        using var fileSystem = Project();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        const string plain = "/game/assets/models/crate.plain.material";
        var texture = MaterialDocument.Load(fileSystem, "/game/assets/models/crate.lacquer.material").Value("BaseColorTexture")!;
        var edited = MaterialDocument.Load(fileSystem, plain);
        edited.Add("DetailNormalTexture", texture);
        edited.Add("DetailNormalStrength", 0.5);
        edited.Add("DetailUvScale", new List<object> { 8.0, 8.0 });
        edited.Add("HeightTexture", texture);
        edited.Add("HeightScale", 0.02);
        edited.Add("HeightSteps", 24L);
        edited.Add("Triplanar", true);
        edited.Add("TriplanarSharpness", 6.0);
        fileSystem.WriteAllBytes(plain, CanonicalTomlWriter.WriteBytes(edited));

        fileSystem.WriteAllBytes(Glb, LacquerGlb(extended: false));
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        await Assert.That(new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run().Errors).IsEmpty();

        var material = Built(fileSystem, "plain");
        await Assert.That(material.Detail).IsEqualTo(new PbrDetail
        {
            NormalStrength = 0.5f, UvTransform = PbrUvTransform.Identity with { Scale = new Vector2(8f, 8f) },
        });
        await Assert.That(material.Height).IsEqualTo(new PbrHeight { Scale = 0.02f, Steps = 24 });
        await Assert.That(material.Triplanar).IsEqualTo(new PbrTriplanar { Sharpness = 6f });
        var document = ExportDocumentReader.ReadMaterial(fileSystem.ReadAllText("/game/build/models/crate.plain.material"));
        await Assert.That(document.DetailNormalTexture).IsEqualTo("models/crate_0.ktx2");
        await Assert.That(document.HeightTexture).IsEqualTo("models/crate_0.ktx2");
    }

    /// <summary>A material without the extensions or the new transforms extracts to the keys it did before #571, so a
    /// document and its sync fingerprint stay as they were.</summary>
    [Test]
    public async Task a_material_without_them_extracts_to_the_keys_it_had()
    {
        using var fileSystem = Project();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();

        var plain = MaterialDocument.Load(fileSystem, "/game/assets/models/crate.plain.material").Select(entry => entry.Key).ToArray();
        await Assert.That(plain).IsEquivalentTo(
        [
            "Name", "MetallicFactor", "RoughnessFactor", "NormalScale", "OcclusionStrength", "AlphaMode", "AlphaCutoff", "DoubleSided",
            "TransmissionFactor", "BaseColorUvOffset", "BaseColorUvScale", "BaseColorUvRotation", "BaseColorTexture",
            "MetallicRoughnessTexture", "NormalTexture", "OcclusionTexture", "EmissiveTexture", "BaseColorFactor", "EmissiveFactor",
        ]);

        var lacquer = MaterialDocument.Load(fileSystem, "/game/assets/models/crate.lacquer.material");
        await Assert.That(lacquer.Value("EmissiveUvRotation")).IsEqualTo(1.25);
        await Assert.That(lacquer.Value("Ior")).IsEqualTo(1.45);
        await Assert.That((IReadOnlyList<object>)lacquer.Value("SheenColorFactor")!).IsEquivalentTo(new object[] { 0.2, 0.3, 0.4 });
    }
}
