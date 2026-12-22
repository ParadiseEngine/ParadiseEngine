using System.Numerics;
using System.Text.Json.Nodes;

using Paradise.Assets.Documents;
using Paradise.Assets.Gltf.Test;
using Paradise.Assets.Project;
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
        await Assert.That(lacquer.Extensions).IsEqualTo(PbrMaterialExtensions.Clearcoat | PbrMaterialExtensions.Sheen
            | PbrMaterialExtensions.Anisotropy | PbrMaterialExtensions.Specular | PbrMaterialExtensions.Ior | PbrMaterialExtensions.Iridescence);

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
        foreach (var removed in new[] { "ClearcoatFactor", "SheenColorFactor", "Ior", "IridescenceFactor", "NormalUvOffset", "EmissiveUvRotation" })
            await Assert.That(keys).DoesNotContain(removed);
        await Assert.That(MaterialDocument.Load(fileSystem, lacquer).Value("BaseColorUvRotation")).IsEqualTo(0.0);

        var again = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(again.Errors).IsEmpty();
        await Assert.That(again.Written.Select(w => w.Path)).DoesNotContain("models/crate.lacquer.material");
        await Assert.That(again.Kept.Where(k => k.Contains("lacquer", StringComparison.Ordinal))).IsEmpty();
        await Assert.That(again.Warnings.Where(w => w.Contains("lacquer", StringComparison.Ordinal))).IsEmpty();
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
