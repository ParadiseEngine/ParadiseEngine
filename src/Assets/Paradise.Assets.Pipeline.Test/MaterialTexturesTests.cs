using System.Text;
using System.Text.Json.Nodes;

using Paradise.Assets.Documents;
using Paradise.Assets.Gltf.Test;
using Paradise.Assets.Project;
using Paradise.Authoring;
using Paradise.Jobs;

using Zio;
using Zio.FileSystems;

namespace Paradise.Assets.Pipeline.Test;

/// <summary>A texture is encoded for the material slot that binds it, whatever its file is called.</summary>
public class MaterialTexturesTests
{
    private static readonly AssetProjectLayout s_layout = new("/game");
    private const string Glb = "/game/assets/models/crate.glb";
    private const string Texture = "/game/assets/models/crate_2.jpg";
    private const string Material = "/game/assets/models/crate.material";

    private static MemoryFileSystem Project(string texture = Texture)
    {
        var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, texture);
        return fileSystem;
    }

    private static CanonicalInlineTable Reference(IFileSystem fileSystem, UPath texture) =>
        AssetReferenceCodec.Write(new AssetReference(SidecarMeta.Load(fileSystem, SidecarMeta.PathFor(texture)).Guid, texture.FullName["/game/assets/".Length..]));

    private static void Bind(MemoryFileSystem fileSystem, UPath material, params (string Slot, UPath Texture)[] bindings)
    {
        var document = new CanonicalTomlTable { { "Name", "crate" } };
        foreach (var (slot, texture) in bindings) document.Add(slot, Reference(fileSystem, texture));
        fileSystem.WriteAllBytes(material, CanonicalTomlWriter.WriteBytes(document));
        if (!fileSystem.FileExists(SidecarMeta.PathFor(material))) ProjectVerifierTests.Mint(fileSystem, material);
    }

    private static void Pin(IFileSystem fileSystem, UPath texture, string preset)
    {
        var sidecar = SidecarMeta.PathFor(texture);
        var meta = SidecarMeta.Load(fileSystem, sidecar);
        meta.SetSetting(TextureImportSettings.Domain, new CanonicalTomlTable { { "preset", preset } });
        meta.Save(fileSystem, sidecar);
    }

    private static object? Pinned(IFileSystem fileSystem, UPath texture) =>
        SidecarMeta.Load(fileSystem, SidecarMeta.PathFor(texture)).Setting(TextureImportSettings.Domain)?.Value("preset");

    private static string Built(IFileSystem fileSystem, string path = "models/crate_2.ktx2") =>
        Encoding.UTF8.GetString(fileSystem.ReadAllBytes("/game/build/" + path)).Split(':')[1];

    private static BuildRunner Runner(IFileSystem fileSystem) => new(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder());

    [Test]
    public async Task every_material_texture_slot_has_a_preset()
    {
        foreach (var key in MaterialDocument.TextureKeys)
        {
            await Assert.That(MaterialTextures.PresetOfSlot(key)).IsNotNull().Because(key);
        }
    }

    [Test]
    [Arguments("NormalTexture", "Normal")]
    [Arguments("ClearcoatNormalTexture", "Normal")]
    [Arguments("DetailNormalTexture", "Normal")]
    [Arguments("MetallicRoughnessTexture", "Data")]
    [Arguments("BaseColorTexture", "Color")]
    public async Task a_texture_with_no_preset_is_encoded_for_the_slot_that_binds_it(string slot, string expected)
    {
        using var fileSystem = Project();
        Bind(fileSystem, Material, (slot, Texture));

        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();

        await Assert.That(Built(fileSystem)).IsEqualTo(expected);
    }

    [Test]
    public async Task parallel_imports_take_the_material_preset_too()
    {
        using var fileSystem = Project();
        Bind(fileSystem, Material, ("NormalTexture", Texture));
        using var workers = new JobWorkerPool(2);

        await Assert.That(new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()) { Workers = workers }.Run().Errors).IsEmpty();

        await Assert.That(Built(fileSystem)).IsEqualTo("Normal");
    }

    [Test]
    public async Task the_sidecar_outranks_the_material_and_the_material_outranks_the_name()
    {
        const string named = "/game/assets/models/wall_normal.png";
        using var fileSystem = Project(named);

        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();
        await Assert.That(Built(fileSystem, "models/wall_normal.ktx2")).IsEqualTo("Normal");

        Bind(fileSystem, Material, ("BaseColorTexture", named));
        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();
        await Assert.That(Built(fileSystem, "models/wall_normal.ktx2")).IsEqualTo("Color");

        Pin(fileSystem, named, "color-linear");
        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();
        await Assert.That(Built(fileSystem, "models/wall_normal.ktx2")).IsEqualTo("ColorLinear");
    }

    [Test]
    public async Task a_texture_two_materials_bind_keeps_the_more_specific_preset()
    {
        using var fileSystem = Project();
        Bind(fileSystem, Material, ("BaseColorTexture", Texture));
        Bind(fileSystem, "/game/assets/models/other.material", ("NormalTexture", Texture));

        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();

        await Assert.That(Built(fileSystem)).IsEqualTo("Normal");
    }

    [Test]
    public async Task a_factor_in_the_alpha_of_its_colours_own_image_leaves_it_colour()
    {
        using var fileSystem = Project();
        Bind(fileSystem, Material, ("SpecularColorTexture", Texture), ("SpecularTexture", Texture));

        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();

        await Assert.That(Built(fileSystem)).IsEqualTo("Color");
    }

    /// <summary>The texture's own files never change here, so only the recorded material use can rebuild it.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task adding_editing_and_deleting_a_material_encodes_its_texture_again(bool warm)
    {
        using var fileSystem = Project();
        var index = AssetIndex.Scan(fileSystem, s_layout.Assets);
        var runner = Runner(fileSystem);
        await Assert.That(runner.Run(sources: index).Errors).IsEmpty();
        await Assert.That(Built(fileSystem)).IsEqualTo("Color");

        Bind(fileSystem, Material, ("NormalTexture", Texture));
        await Assert.That(Rebuild().Errors).IsEmpty();
        await Assert.That(Built(fileSystem)).IsEqualTo("Normal");

        Bind(fileSystem, Material, ("OcclusionTexture", Texture));
        await Assert.That(Rebuild().Errors).IsEmpty();
        await Assert.That(Built(fileSystem)).IsEqualTo("Data");

        fileSystem.DeleteFile(Material);
        fileSystem.DeleteFile(Material + ".meta");
        await Assert.That(Rebuild().Errors).IsEmpty();
        await Assert.That(Built(fileSystem)).IsEqualTo("Color");

        BuildResult Rebuild()
        {
            if (!warm) return Runner(fileSystem).Run();
            index.Refresh(fileSystem, Material);
            return runner.Run(sources: index, changedPaths: new HashSet<UPath> { Material });
        }
    }

    [Test]
    public async Task a_material_edit_that_moves_no_texture_reuses_the_encode()
    {
        using var fileSystem = Project();
        Bind(fileSystem, Material, ("NormalTexture", Texture));
        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();
        var stamp = fileSystem.GetLastWriteTime("/game/build/models/crate_2.ktx2");

        Bind(fileSystem, Material, ("NormalTexture", Texture), ("ClearcoatNormalTexture", Texture));
        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();

        await Assert.That(fileSystem.GetLastWriteTime("/game/build/models/crate_2.ktx2")).IsEqualTo(stamp);
    }

    [Test]
    [Arguments("color")]
    [Arguments("color-linear")]
    [Arguments("data")]
    public async Task verify_refuses_a_normal_map_whose_sidecar_sets_another_preset(string preset)
    {
        using var fileSystem = Project();
        Bind(fileSystem, Material, ("NormalTexture", Texture));
        Pin(fileSystem, Texture, preset);

        var finding = ProjectVerifier.Verify(fileSystem, s_layout).Single();

        await Assert.That(finding.Severity).IsEqualTo(VerifySeverity.Error);
        await Assert.That(finding.Path).IsEqualTo((UPath)Material);
        await Assert.That(finding.Message).Contains("NormalTexture");
        await Assert.That(finding.Message).Contains("models/crate_2.jpg");
        await Assert.That(finding.Message).Contains($"\"{preset}\"");
        await Assert.That(Runner(fileSystem).Run().Succeeded).IsFalse();
    }

    [Test]
    public async Task verify_accepts_a_normal_map_set_to_normal_or_to_nothing()
    {
        using var fileSystem = Project();
        Bind(fileSystem, Material, ("NormalTexture", Texture));
        await Assert.That(ProjectVerifier.Verify(fileSystem, s_layout)).IsEmpty();

        Pin(fileSystem, Texture, "normal");
        await Assert.That(ProjectVerifier.Verify(fileSystem, s_layout)).IsEmpty();
    }

    [Test]
    public async Task a_warm_build_refuses_a_preset_set_wrongly_since_the_last_one()
    {
        using var fileSystem = Project();
        Bind(fileSystem, Material, ("NormalTexture", Texture));
        var index = AssetIndex.Scan(fileSystem, s_layout.Assets);
        var runner = Runner(fileSystem);
        await Assert.That(runner.Run(sources: index).Errors).IsEmpty();

        Pin(fileSystem, Texture, "color");
        index.Refresh(fileSystem, Texture);
        var result = runner.Run(sources: index, changedPaths: new HashSet<UPath> { Texture + ".meta" });

        await Assert.That(result.Errors.Single()).Contains("NormalTexture");
    }

    /// <summary>The reported vending machine: three images named by index, which the material alone tells apart.</summary>
    private static byte[] VendingMachine(bool swapped = false)
    {
        var b = new GlbTestBuilder();
        var textures = Enumerable.Range(0, 3)
            .Select(i => b.AddTexture(source: b.AddImage([0xFF, 0xD8, 0xFF, (byte)i], "image/jpeg")))
            .ToArray();
        var (color, normal) = swapped ? (2, 0) : (0, 2);
        b.AddMaterial(new JsonObject
        {
            ["name"] = "machine",
            ["pbrMetallicRoughness"] = new JsonObject
            {
                ["baseColorTexture"] = new JsonObject { ["index"] = textures[color] },
                ["metallicRoughnessTexture"] = new JsonObject { ["index"] = textures[1] },
            },
            ["normalTexture"] = new JsonObject { ["index"] = textures[normal] },
        });
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        b.SetSceneRoots(b.AddNode(mesh: b.AddMesh(GlbTestBuilder.Primitive(position, material: 0)), name: "Machine"));
        return b.Build();
    }

    private static MemoryFileSystem Imported()
    {
        var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.WriteAllBytes(Glb, VendingMachine());
        ProjectVerifierTests.Mint(fileSystem, Glb);
        return fileSystem;
    }

    private static UPath Image(int index) => $"/game/assets/models/crate_{index}.jpg";

    [Test]
    public async Task extract_records_what_each_image_holds_and_the_build_encodes_it_so()
    {
        using var fileSystem = Imported();

        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();

        await Assert.That(Pinned(fileSystem, Image(0))).IsEqualTo("color");
        await Assert.That(Pinned(fileSystem, Image(1))).IsEqualTo("data");
        await Assert.That(Pinned(fileSystem, Image(2))).IsEqualTo("normal");
        await Assert.That(ProjectVerifier.Verify(fileSystem, s_layout).Where(f => f.Severity == VerifySeverity.Error)).IsEmpty();
        await Assert.That(Runner(fileSystem).Run().Errors).IsEmpty();
        await Assert.That(Built(fileSystem)).IsEqualTo("Normal");
    }

    [Test]
    public async Task a_re_export_that_swaps_two_images_slots_updates_the_presets_extract_recorded()
    {
        using var fileSystem = Imported();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        fileSystem.WriteAllBytes(Glb, VendingMachine(swapped: true));

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(Pinned(fileSystem, Image(0))).IsEqualTo("normal");
        await Assert.That(Pinned(fileSystem, Image(2))).IsEqualTo("color");
        await Assert.That(result.Written.Any(w => w.Path == "models/crate_2.jpg.meta" && w.Note!.Contains("'normal' is 'color' now"))).IsTrue();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Written).IsEmpty();
    }

    [Test]
    public async Task extract_leaves_an_authors_preset_and_an_image_that_has_none()
    {
        using var fileSystem = Imported();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        Pin(fileSystem, Image(0), "color-linear");
        var unset = SidecarMeta.Load(fileSystem, SidecarMeta.PathFor(Image(1)));
        unset.RemoveSetting(TextureImportSettings.Domain);
        unset.Save(fileSystem, SidecarMeta.PathFor(Image(1)));
        fileSystem.WriteAllBytes(Glb, VendingMachine(swapped: true));

        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();

        await Assert.That(Pinned(fileSystem, Image(0))).IsEqualTo("color-linear");
        await Assert.That(Pinned(fileSystem, Image(1))).IsNull();
    }
}
