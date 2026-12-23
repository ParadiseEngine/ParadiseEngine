using TUnit.Assertions.Enums;
using System.Text;

using Paradise.Assets.Documents;
using Paradise.Assets.Project;
using Paradise.Diagnostics;

namespace Paradise.Assets.Pipeline.Test;

public class BuildRunnerTests
{
    private static readonly AssetProjectLayout s_layout = new("/game");

    internal sealed class FakeEncoder : ITextureEncoder
    {
        public int Encodes;
        public bool Fail;
        public TextureQuality? LastQuality;

        public string Identity { get; set; } = "fake-ktx 1.0";

        public string CacheKey(byte[] source, string sourceExtension, TexturePreset preset, TextureQuality quality)
            => ArtifactDigest.Compute(source, sourceExtension, preset.ToString(), quality.ToString(), Identity);

        public bool TryEncode(byte[] source, string sourceExtension, TexturePreset preset, TextureQuality quality, out byte[] ktx2, out string error)
        {
            Encodes++;
            LastQuality = quality;
            if (Fail)
            {
                ktx2 = [];
                error = "injected encode failure";
                return false;
            }

            ktx2 = Encoding.UTF8.GetBytes($"ktx2:{preset}:{Convert.ToHexStringLower(source)}");
            error = "";
            return true;
        }

        public int Decodes;

        /// <summary>Reads what <see cref="PngImage"/> writes: one unfiltered RGBA8 IDAT.</summary>
        public bool TryDecode(byte[] source, string sourceExtension, out DecodedImage image, out string error)
        {
            Decodes++;
            image = ReadPng(source);
            error = "";
            return true;
        }
    }

    internal static DecodedImage ReadPng(byte[] png)
    {
        var width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33));
        using var inflate = new System.IO.Compression.ZLibStream(new MemoryStream(png, 41, length), System.IO.Compression.CompressionMode.Decompress);
        using var rows = new MemoryStream();
        inflate.CopyTo(rows);
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++) rows.GetBuffer().AsSpan(y * (width * 4 + 1) + 1, width * 4).CopyTo(rgba.AsSpan(y * width * 4));
        return new DecodedImage(width, height, rgba);
    }

    /// <summary>The preset and pixels a <see cref="FakeEncoder"/> output was encoded from.</summary>
    internal static (string Preset, DecodedImage Image) ReadFake(byte[] ktx2)
    {
        var parts = Encoding.UTF8.GetString(ktx2).Split(':');
        return (parts[1], ReadPng(Convert.FromHexString(parts[2])));
    }

    [Test]
    public async Task a_texture_project_builds_and_records_a_manifest()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        var encoder = new FakeEncoder();

        var result = new BuildRunner(fileSystem, s_layout, encoder).Run();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.AssetCount).IsEqualTo(1);
        await Assert.That(fileSystem.FileExists("/game/build/textures/fire.ktx2")).IsTrue();
        var manifest = fileSystem.ReadAllText("/game/build/manifest.json");
        await Assert.That(manifest).Contains("\"path\": \"textures/fire.ktx2\"");
        await Assert.That(manifest).Contains("\"source\": \"textures/fire.png\"");
        await Assert.That(manifest).Contains("\"guid\": ");
    }

    [Test]
    public async Task progress_walks_every_buildable_source_and_ends_at_finish()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/ice.png");
        var reports = new List<BuildProgress>();

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(progress: reports.Add);

        await Assert.That(result.Succeeded).IsTrue();
        var walked = reports.Where(report => report.Stage == BuildStage.Assets).ToList();
        // Sidecars and the manifest are not built, so they are not steps: the two textures are.
        await Assert.That(walked.Select(report => report.Current).Where(current => current!.EndsWith(".png", StringComparison.Ordinal)).Count()).IsEqualTo(2);
        await Assert.That(walked.All(report => report.Total == walked.Count && report.Current is not null && !report.Current.EndsWith(".meta", StringComparison.Ordinal))).IsTrue();
        await Assert.That(walked.Select(report => report.Done)).IsEquivalentTo(Enumerable.Range(0, walked.Count));
        await Assert.That(reports.Select(report => report.Stage).Distinct()).IsEquivalentTo(new[] { BuildStage.Verify, BuildStage.Assets, BuildStage.Finish });
        await Assert.That(reports[^1].Stage).IsEqualTo(BuildStage.Finish);
    }

    [Test]
    public async Task the_second_build_serves_textures_from_the_cache()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        var encoder = new FakeEncoder();
        var runner = new BuildRunner(fileSystem, s_layout, encoder);

        await Assert.That(runner.Run().Succeeded).IsTrue();
        fileSystem.DeleteDirectory("/game/build", isRecursive: true);
        await Assert.That(runner.Run().Succeeded).IsTrue();

        // One encode total: the rebuild after deleting build/ came from .editor/cache.
        await Assert.That(encoder.Encodes).IsEqualTo(1);
        await Assert.That(fileSystem.FileExists("/game/build/textures/fire.ktx2")).IsTrue();
    }

    [Test]
    public async Task the_sidecar_preset_and_the_profile_quality_reach_the_encoder()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.WriteAllText(
            "/game/assets/project.toml",
            "name = \"x\"\nschema_version = 1\n\n[build.profiles.fastdev]\ntexture_quality = \"fast\"\n");
        fileSystem.WriteAllBytes("/game/assets/textures/fire.png", [1]);
        var meta = SidecarMeta.Mint();
        meta.Importer = "texture";
        meta.SetSetting(TextureImportSettings.Domain, new CanonicalTomlTable { { "preset", "normal" } });
        meta.Save(fileSystem, "/game/assets/textures/fire.png.meta");
        var encoder = new FakeEncoder();

        var result = new BuildRunner(fileSystem, s_layout, encoder).Run("fastdev");

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(encoder.LastQuality).IsEqualTo(TextureQuality.Fast);
        var built = Encoding.UTF8.GetString(fileSystem.ReadAllBytes("/game/build/textures/fire.ktx2"));
        await Assert.That(built).Contains(":Normal:");
    }

    [Test]
    public async Task two_primary_outputs_under_one_identity_fail_the_build_by_name()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        IReadOnlyList<IAssetImporter> chain = [new TwinOutputImporter()];
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk", chain);

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: chain).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("audio/init.bnk");
        await Assert.That(result.Errors[0]).Contains("audio/init.bank");
        await Assert.That(fileSystem.FileExists("/game/build/manifest.json")).IsFalse();
    }

    /// <summary>Writes the source at two extensions, both "primary" by stem, so one guid would name two files.</summary>
    private sealed class TwinOutputImporter : IAssetImporter
    {
        public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".bnk");

        public string Name => "twin";

        public bool RecordsIdentity => true;

        public bool Import(ImportContext context, List<string> errors)
        {
            if (!context.HasExtension(".bnk")) return false;
            context.Output.WriteAllBytes("/" + context.Source, [1]);
            context.Output.WriteAllBytes("/" + Path.ChangeExtension(context.Source, ".bank"), [1]);
            return true;
        }
    }

    [Test]
    public async Task audio_copies_through_byte_identical()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.CreateDirectory("/game/assets/audio");
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/build/audio/init.bnk"))
            .IsEquivalentTo(fileSystem.ReadAllBytes("/game/assets/audio/init.bnk"), CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_glb_builds_nothing_its_extracted_assets_do()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsTrue();
        // The source container ships no output; its extracted reference documents cook the runtime assets.
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.glb")).IsFalse();
    }

    [Test]
    public async Task config_documents_are_emitted_canonically_for_toml_profiles()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteDocument(
            fileSystem, "/game/assets/config/game.toml", "# authored comment\nb = 2\na = 1\n");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsTrue();
        // Values verbatim, formatting canonical, comments dropped — build output is derived.
        await Assert.That(fileSystem.ReadAllText("/game/build/config/game.toml")).IsEqualTo("b = 2\na = 1\n");
    }

    /// <summary>inf is legal TOML with no JSON spelling: a json-profile build reports it against the file, not as an unhandled exception (issue #211).</summary>
    [Test]
    public async Task a_config_holding_inf_fails_a_json_build_with_a_named_error()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject(documentFormat: "json");
        ProjectVerifierTests.WriteDocument(fileSystem, "/game/assets/config/game.toml", "[limits]\nmax = inf\n");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run("dev");

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("config/game.toml");
        await Assert.That(result.Errors[0]).Contains("limits.max");
        await Assert.That(fileSystem.FileExists("/game/build/config/game.json")).IsFalse();
    }

    [Test]
    public async Task a_document_bakes_to_the_export_contract()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject(documentFormat: "json");
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/levels/district.prefab");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run("dev");

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(result.Succeeded).IsTrue();

        // The extension changes because the built form is the contract, not the authoring source.
        // Since v6 the well-known payloads cross over untouched — the meta component, its type
        // string, and the authored identity all survive into the contract.
        var baked = fileSystem.ReadAllText("/game/build/levels/district.json");
        await Assert.That(baked).Contains("\"Entities\"");
        await Assert.That(baked).Contains("\"meta\"");
        await Assert.That(baked).Contains("\"SchemaVersion\": 6");
    }

    [Test]
    public async Task a_document_builds_to_toml_and_reads_back_as_the_contract()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/levels/district.prefab");

        // No document_format declared, so BuildProfile.Default applies -- and its default is TOML,
        // which used to be a promise the pipeline could not keep.
        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/levels/district.toml")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/levels/district.json")).IsFalse();

        // Written as the contract, not as the authoring document: a baked level, readable by the
        // runtime's own reader.
        var level = Paradise.Export.Serialization.ExportTomlReader.ReadPrefab(
            fileSystem.ReadAllText("/game/build/levels/district.toml"));
        await Assert.That(level.Entities.Count).IsEqualTo(1);
    }

    [Test]
    public async Task the_profile_chooses_the_document_format()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject("json");
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/levels/district.prefab");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run("dev");

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/levels/district.json")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/levels/district.toml")).IsFalse();
    }

    [Test]
    public async Task a_verify_error_refuses_the_build()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.WriteAllBytes("/game/assets/textures/fire.png", [1]); // no sidecar

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("no sidecar");
    }

    [Test]
    public async Task a_missing_encoder_fails_only_when_textures_exist()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk");

        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder: null).Run().Succeeded).IsTrue();

        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        var result = new BuildRunner(fileSystem, s_layout, encoder: null).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("no ktx CLI");
    }

    [Test]
    public async Task an_encode_failure_names_the_texture()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder { Fail = true }).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("textures/fire.png");
        await Assert.That(result.Errors[0]).Contains("injected encode failure");
    }

    [Test]
    public async Task an_unknown_profile_is_refused_naming_the_declared_ones()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run("release");

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("no build profile 'release'");
    }

    /// <summary>No name is privileged, <c>dev</c> included.</summary>
    /// <remarks>
    /// The runner used to fall back to the defaults for an undeclared profile CALLED "dev",
    /// which made one English word mean something to a library that has no business having an
    /// opinion about it — and quietly diverged from whatever the CLI's <c>--profile</c> default
    /// happened to be, since the two hardcoded the string independently. Asking for a profile
    /// that does not exist is now an error whatever it is called; asking for none is null.
    /// </remarks>
    [Test]
    public async Task an_undeclared_profile_named_dev_is_refused_like_any_other()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run("dev");

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("no build profile 'dev'");
    }

    [Test]
    public async Task naming_no_profile_builds_the_defaults_against_a_manifest_that_declares_none()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/levels/district.prefab");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        // BuildProfile.Default is TOML, so the document lands as .toml -- a project is buildable
        // before it has written a profiles table at all, which is what null is for.
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/levels/district.toml")).IsTrue();

        // Recorded as "", which no declared profile can be: the manifest reader refuses an empty
        // profile name, so an unnamed build never shares a build-index key with a named one.
        await Assert.That(fileSystem.ReadAllText("/game/build/manifest.json"))
            .Contains("\"profile\": \"\"");
    }

    [Test]
    public async Task naming_no_profile_builds_the_manifests_default_profile_and_records_its_name()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.WriteAllText(
            "/game/assets/project.toml",
            "name = \"x\"\nschema_version = 1\n\n[build]\ndefault_profile = \"iterate\"\n\n[build.profiles.iterate]\ntexture_quality = \"fast\"\n\n[build.profiles.ship]\ntexture_quality = \"full\"\n");
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        var encoder = new FakeEncoder();

        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Succeeded).IsTrue();
        await Assert.That(encoder.LastQuality).IsEqualTo(TextureQuality.Fast);
        // Recorded under the resolved name, so it shares a build index with an explicit --profile iterate.
        await Assert.That(fileSystem.ReadAllText("/game/build/manifest.json")).Contains("\"profile\": \"iterate\"");

        // A named profile still wins.
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run("ship").Succeeded).IsTrue();
        await Assert.That(encoder.LastQuality).IsEqualTo(TextureQuality.Full);
    }

    [Test]
    public async Task the_play_target_writes_the_editor_tree_in_the_same_shape()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/textures/fire.ktx2")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/manifest.json")).IsTrue();
        await Assert.That(fileSystem.DirectoryExists("/game/build")).IsFalse();
    }

    [Test]
    public async Task the_play_target_keeps_the_prefab_extension()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/levels/district.prefab");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/levels/district.prefab")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/levels/district.toml")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/levels/district.json")).IsFalse();

        var level = Paradise.Export.Serialization.ExportTomlReader.ReadPrefab(
            fileSystem.ReadAllText("/game/.editor/play/levels/district.prefab"));
        await Assert.That(level.Entities.Count).IsEqualTo(1);
    }

    [Test]
    public async Task play_keeps_prefab_even_when_the_profile_is_json()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject("json");
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/levels/district.prefab");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run("dev", ProjectOutputTarget.Play);

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/levels/district.prefab")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/levels/district.json")).IsFalse();
    }

    [Test]
    public async Task no_manifest_is_written_on_a_failed_build()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");

        // A failing encode, because a document no longer fails a TOML build -- it builds one.
        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder { Fail = true }).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/build/manifest.json")).IsFalse();
    }

    // the import chain

    /// <summary>An importer that answers whatever it is told, so a chain can be arranged.</summary>
    private sealed class StubImporter(string name, string extension, bool handles) : IAssetImporter
    {
        public bool Claims(ImportCandidate candidate) => handles && candidate.HasExtension(extension);

        public int Offers;

        public string Name => name;

        public bool RecordsIdentity => true;

        public bool Import(ImportContext context, List<string> errors)
        {
            if (!context.HasExtension(extension)) return false;

            Offers++;
            if (!handles) return false;

            context.Output.WriteAllBytes("/" + context.Source + $".{name}", [7]);
            return true;
        }
    }

    [Test]
    public async Task an_appended_importer_shadows_the_built_in_it_replaces()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        var mine = new StubImporter("mine", ".glb", handles: true);
        IReadOnlyList<IAssetImporter> chain = [.. AssetImporters.All, mine];
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb", chain);

        // The whole reason the chain is walked backwards: a project extends the pipeline by
        // APPENDING, and what it appends has to win against the built-in it is replacing — for
        // an asset minted under that chain; one recorded earlier keeps its importer until edited.
        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: chain).Run();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.glb.mine")).IsTrue();
        // The recorded custom importer owns the output; the built-in model importer is not invoked.
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.glb")).IsFalse();
    }

    [Test]
    public async Task an_importer_that_does_not_claim_is_never_offered_and_the_claimant_builds()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb");
        var passive = new StubImporter("passive", ".glb", handles: false);

        var result = new BuildRunner(
            fileSystem, s_layout, new FakeEncoder(), importers: [.. AssetImporters.All, passive]).Run();

        await Assert.That(result.Succeeded).IsTrue();
        // The sidecar names 'glb'; a build does not search, so the appended non-claimant is never asked.
        await Assert.That(passive.Offers).IsEqualTo(0);
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.glb.passive")).IsFalse();
    }

    [Test]
    public async Task the_recorded_importer_is_used_without_searching_the_chain()
    {
        // A decoy appended last would win a new claim; the sidecar still names 'glb', so it is never asked.
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb");
        var decoy = new StubImporter("decoy", ".glb", handles: true);

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: [.. AssetImporters.All, decoy]).Run();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(decoy.Offers).IsEqualTo(0);
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.glb.decoy")).IsFalse();
    }

    [Test]
    public async Task a_hand_picked_importer_is_honoured()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb");
        var mine = new StubImporter("mine", ".glb", handles: true);
        var meta = SidecarMeta.Load(fileSystem, "/game/assets/models/crate.glb.meta");
        meta.Importer = "mine";
        meta.Save(fileSystem, "/game/assets/models/crate.glb.meta");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: [.. AssetImporters.All, mine]).Run();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(mine.Offers).IsEqualTo(1);
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.glb.mine")).IsTrue();
    }

    [Test]
    public async Task a_recorded_importer_the_chain_lacks_fails_the_build_naming_the_chain()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb");
        var meta = SidecarMeta.Load(fileSystem, "/game/assets/models/crate.glb.meta");
        meta.Importer = "mine";
        meta.Save(fileSystem, "/game/assets/models/crate.glb.meta");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("names importer 'mine'");
        await Assert.That(result.Errors[0]).Contains("mesh");
    }

    [Test]
    public async Task a_recorded_importer_that_declines_the_asset_is_an_error_not_a_skip()
    {
        // A hand edit that is wrong should be loud: a silent skip ships a tree missing the asset.
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb");
        var meta = SidecarMeta.Load(fileSystem, "/game/assets/models/crate.glb.meta");
        meta.Importer = "texture";
        meta.Save(fileSystem, "/game/assets/models/crate.glb.meta");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("names importer 'texture'");
        await Assert.That(result.Errors[0]).Contains("declined");
    }

    [Test]
    public async Task an_asset_nobody_claims_is_built_by_nobody()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/notes.txt");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        // Unclaimed is not an error -- verify already warned about it, and the build simply has
        // nothing to do. There is no classification gate saying so; the chain running out IS it.
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/notes.txt")).IsFalse();
    }

    [Test]
    public async Task the_manifest_configures_the_build_rather_than_being_built_by_it()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        // project.toml is a `.toml` the config importer must decline: compiling it would ship
        // the source project's profiles into the tree as if they were game data.
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/project.toml")).IsFalse();
    }

    // identity in the built tree

    [Test]
    public async Task neither_tree_copies_source_sidecars_the_manifest_is_the_database()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        var guid = DocumentGuid.Format(SidecarMeta.Load(fileSystem, "/game/assets/audio/crate.bnk.meta").Guid);

        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);
        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Build);

        await Assert.That(fileSystem.FileExists("/game/.editor/play/audio/crate.bnk.meta")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/build/audio/crate.bnk.meta")).IsFalse();

        var play = BuildManifest.Load(fileSystem, "/game/.editor/play/manifest.json");
        var recorded = play.FindByGuid(guid);
        await Assert.That(recorded).IsNotNull();
        await Assert.That(recorded!.Path).IsEqualTo("audio/crate.bnk");
        await Assert.That(recorded.Source).IsEqualTo("audio/crate.bnk");
        await Assert.That(recorded.Sha256).IsNotEmpty();
        await Assert.That(recorded.Size).IsEqualTo(3);
        await Assert.That(play.FindByGuid(guid)!.Guid).IsEqualTo(guid);

        await Assert.That(play.ByGuid.ContainsKey(guid)).IsTrue();
        await Assert.That(play.ByGuid[guid].Path).IsEqualTo("audio/crate.bnk");
        await Assert.That(play.ByGuid[guid].Sha256).IsEqualTo(recorded.Sha256);
        await Assert.That(fileSystem.ReadAllText("/game/.editor/play/manifest.json"))
            .Contains($"\"{guid}\":");
    }

    // the build index


    [Test]
    public async Task a_changed_source_is_rebuilt()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);

        fileSystem.WriteAllBytes("/game/assets/audio/crate.bnk", [4, 5, 6]);
        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);

        await Assert.That(fileSystem.ReadAllBytes("/game/.editor/play/audio/crate.bnk")).IsEquivalentTo(new byte[] { 4, 5, 6 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_changed_sidecar_rebuilds_the_asset_it_describes()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);
        fileSystem.WriteAllBytes("/game/.editor/play/audio/crate.bnk", [9, 9, 9]);

        // A new sidecar means a new GUID, which lands in the manifest -- so the asset's output
        // changed even though not one of its own bytes did. A key blind to this would keep
        // serving the old identity.
        ProjectVerifierTests.Mint(fileSystem, "/game/assets/audio/crate.bnk");
        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);

        await Assert.That(fileSystem.ReadAllBytes("/game/.editor/play/audio/crate.bnk")).IsEquivalentTo(new byte[] { 1, 2, 3 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_deleted_output_is_rebuilt_even_though_the_source_is_unchanged()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);

        fileSystem.DeleteFile("/game/.editor/play/audio/crate.bnk");
        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);

        await Assert.That(fileSystem.FileExists("/game/.editor/play/audio/crate.bnk")).IsTrue();
    }

    [Test]
    public async Task an_index_from_another_target_is_not_trusted()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play);

        // Hand the BUILD tree the PLAY tree's index. One source compiles to different artifacts
        // per profile and target, so reusing across them is the silently-wrong-artifact failure.
        fileSystem.CreateDirectory("/game/build");
        fileSystem.CopyFile("/game/.editor/play/.build-index.json", "/game/build/.build-index.json", overwrite: true);

        new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Build);

        await Assert.That(fileSystem.FileExists("/game/build/audio/crate.bnk")).IsTrue();
    }

    /// <summary>A converted model's GLB is derived on the host, out of the index's sight, so only a model-cooking importer's signature can see a new Blender re-export an unchanged source — and only a project with one should pay for asking.</summary>
    [Test]
    [Arguments("/game/assets/models/crate.blend", true)]
    [Arguments("/game/assets/models/crate.glb", false)]
    public async Task a_different_blender_rebuilds_only_a_project_with_a_converted_source(string model, bool rebuilt)
    {
        var encoder = new FakeEncoder();
        var asked = 0;
        var blender = "";
        string? Version()
        {
            asked++;
            return blender;
        }

        // Without the model importer nothing reads the model, so no Blender runs; the signature
        // goes by the source's extension alone. One model-cooking importer keeps the count exact.
        string[] modelImporters = ["glb", "mesh", "skinnedmesh", "animation"];
        IReadOnlyList<IAssetImporter> importers =
        [
            .. AssetImporters.All.Where(importer => !modelImporters.Contains(importer.Name)),
            new MeshImporter { BlenderVersion = Version },
        ];
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk", importers);
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, model, importers);
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png", importers);
        BuildResult Build(string version)
        {
            blender = version;
            return new BuildRunner(fileSystem, s_layout, encoder, importers: importers).Run(null, ProjectOutputTarget.Play);
        }

        await Assert.That(Build("Blender 4.4.0").Succeeded).IsTrue();
        fileSystem.DeleteDirectory("/game/.editor/cache", isRecursive: true);
        await Assert.That(Build("Blender 5.2.1").Succeeded).IsTrue();

        await Assert.That(encoder.Encodes).IsEqualTo(rebuilt ? 2 : 1);
        await Assert.That(asked).IsEqualTo(rebuilt ? 2 : 0);
    }

    // the index tracks every input, not a flag (#201)

    /// <summary>A changed nested prefab invalidates the built scene that instances it.</summary>
    [Test]
    public async Task a_scene_is_rebuilt_when_a_prefab_it_instances_changes()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/prefabs/crate.prefab");
        var crateGuid = SidecarMeta.Load(fileSystem, "/game/assets/prefabs/crate.prefab.meta").Guid;
        var scene = new PrefabDocument();
        var instance = PrefabObject.WithMeta(Guid.NewGuid(), "crate_01");
        instance.Prefab = new Paradise.Authoring.AssetReference(crateGuid, "prefabs/crate.prefab");
        scene.Objects.Add(instance);
        PrefabDocumentSerializer.Save(fileSystem, "/game/assets/levels/scene.prefab", scene);
        ProjectVerifierTests.MintDocumentSidecar(fileSystem, "/game/assets/levels/scene.prefab");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Errors).IsEmpty();
        var first = fileSystem.ReadAllText("/game/build/levels/scene.toml");


        var crate = PrefabDocumentSerializer.Load(fileSystem, "/game/assets/prefabs/crate.prefab");
        crate.Objects.Add(PrefabObject.WithMeta(Guid.NewGuid(), "lid", parent: crate.Objects[0].Guid));
        PrefabDocumentSerializer.Save(fileSystem, "/game/assets/prefabs/crate.prefab", crate);
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Errors).IsEmpty();

        var second = fileSystem.ReadAllText("/game/build/levels/scene.toml");
        await Assert.That(second).IsNotEqualTo(first);
        await Assert.That(second).Contains("lid");
    }

    /// <summary>A rename done outside `mv` — Finder, `git mv` — leaves every reference into the asset spelling the old path. The guid still names it, so the build must not care.</summary>
    [Test]
    public async Task a_prefab_instance_whose_path_a_rename_left_stale_still_builds()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/prefabs/barrel.prefab");
        var barrel = PrefabDocumentSerializer.Load(fileSystem, "/game/assets/prefabs/barrel.prefab");
        barrel.Objects.Add(PrefabObject.WithMeta(Guid.NewGuid(), "lid", parent: barrel.Objects[0].Guid));
        PrefabDocumentSerializer.Save(fileSystem, "/game/assets/prefabs/barrel.prefab", barrel);
        var guid = SidecarMeta.Load(fileSystem, "/game/assets/prefabs/barrel.prefab.meta").Guid;

        var scene = new PrefabDocument();
        var instance = PrefabObject.WithMeta(Guid.NewGuid(), "barrel_01");
        instance.Prefab = new Paradise.Authoring.AssetReference(guid, "prefabs/crate.prefab");
        scene.Objects.Add(instance);
        PrefabDocumentSerializer.Save(fileSystem, "/game/assets/levels/scene.prefab", scene);
        ProjectVerifierTests.MintDocumentSidecar(fileSystem, "/game/assets/levels/scene.prefab");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        // The child comes only from the prefab, so it is there exactly when the guid found it.
        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.ReadAllText("/game/build/levels/scene.toml")).Contains("lid");
    }

    /// <summary>The instance resolved by guid; the reference the bake FLATTENS must point at the built path of that same asset, not at the stale one nothing wrote.</summary>
    [Test]
    public async Task a_stale_reference_bakes_the_path_its_asset_actually_built_to()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteDocument(fileSystem, "/game/assets/materials/patina.toml", "a = 1\n");
        var guid = SidecarMeta.Load(fileSystem, "/game/assets/materials/patina.toml.meta").Guid;
        ProjectVerifierTests.WriteDocumentWith(fileSystem, "/game/assets/levels/scene.prefab", new CanonicalTomlTable
        {
            {
                "Material",
                AssetReferenceCodec.Write(new Paradise.Authoring.AssetReference(guid, "materials/rust.toml"))
            },
        });

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Errors).IsEmpty();
        var baked = fileSystem.ReadAllText("/game/build/levels/scene.toml");
        await Assert.That(baked).Contains("materials/patina.toml");
        await Assert.That(baked).DoesNotContain("materials/rust.toml");
    }

    /// <summary>A reference is flattened to the referenced asset's BUILT path, so where that asset lives is an input of this one — and a rename that touches not one byte of the referencing document must still rebuild it.</summary>
    [Test]
    public async Task moving_a_referenced_asset_rebuilds_the_document_that_references_it()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteDocument(fileSystem, "/game/assets/materials/rust.toml", "a = 1\n");
        var guid = SidecarMeta.Load(fileSystem, "/game/assets/materials/rust.toml.meta").Guid;
        ProjectVerifierTests.WriteDocumentWith(fileSystem, "/game/assets/levels/scene.prefab", new CanonicalTomlTable
        {
            {
                "Material",
                AssetReferenceCodec.Write(new Paradise.Authoring.AssetReference(guid, "materials/rust.toml"))
            },
        });
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Errors).IsEmpty();
        await Assert.That(fileSystem.ReadAllText("/game/build/levels/scene.toml")).Contains("materials/rust.toml");

        // A Finder rename: the file and its sidecar move, and no document is rewritten.
        fileSystem.MoveFile("/game/assets/materials/rust.toml", "/game/assets/materials/patina.toml");
        fileSystem.MoveFile("/game/assets/materials/rust.toml.meta", "/game/assets/materials/patina.toml.meta");

        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Errors).IsEmpty();
        await Assert.That(fileSystem.ReadAllText("/game/build/levels/scene.toml")).Contains("materials/patina.toml");
    }


    [Test]
    public async Task a_different_encoder_rebuilds_every_texture()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        var encoder = new FakeEncoder();
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Succeeded).IsTrue();

        encoder.Identity = "fake-ktx 2.0";
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Succeeded).IsTrue();

        await Assert.That(encoder.Encodes).IsEqualTo(2);
    }

    /// <summary>The profile reaches importers as settings, not as a file they read, so the manifest is folded into the index environment.</summary>
    [Test]
    public async Task a_changed_profile_setting_rebuilds_what_depends_on_it()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.WriteAllText("/game/assets/project.toml", "name = \"x\"\nschema_version = 1\n\n[build.profiles.dev]\ntexture_quality = \"full\"\n");
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        var encoder = new FakeEncoder();
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run("dev").Succeeded).IsTrue();
        await Assert.That(encoder.LastQuality).IsEqualTo(TextureQuality.Full);

        fileSystem.WriteAllText("/game/assets/project.toml", "name = \"x\"\nschema_version = 1\n\n[build.profiles.dev]\ntexture_quality = \"fast\"\n");
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run("dev").Succeeded).IsTrue();

        await Assert.That(encoder.Encodes).IsEqualTo(2);
        await Assert.That(encoder.LastQuality).IsEqualTo(TextureQuality.Fast);
    }

    [Test]
    public async Task a_texture_served_from_the_cache_is_in_the_manifest()
    {
        // CopyFileCross unwraps a composed destination, so a cache hit used to land in the tree
        // without passing the recording mount — and the manifest lost the texture.
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        var encoder = new FakeEncoder();
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Succeeded).IsTrue();
        fileSystem.DeleteDirectory("/game/build", isRecursive: true);

        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Succeeded).IsTrue();

        await Assert.That(encoder.Encodes).IsEqualTo(1);
        await Assert.That(fileSystem.ReadAllText("/game/build/manifest.json")).Contains("\"path\": \"textures/fire.ktx2\"");
    }

    /// <summary>An encoder whose output has a checkable shape: "ktx2:" and the source, the way a real one checks the KTX2 container.</summary>
    private sealed class CheckingEncoder : ITextureEncoder
    {
        public int Encodes;

        public string Identity => "checking-ktx 1.0";

        public string CacheKey(byte[] source, string sourceExtension, TexturePreset preset, TextureQuality quality)
            => ArtifactDigest.Compute(source, sourceExtension, preset.ToString(), quality.ToString(), Identity);

        public bool TryEncode(byte[] source, string sourceExtension, TexturePreset preset, TextureQuality quality, out byte[] ktx2, out string error)
        {
            Encodes++;
            ktx2 = Encoding.UTF8.GetBytes($"ktx2:{Convert.ToHexStringLower(source)}");
            error = "";
            return true;
        }

        public string? Problem(byte[] ktx2) => Encoding.UTF8.GetString(ktx2).StartsWith("ktx2:", StringComparison.Ordinal) ? null : "not ktx2";
    }

    /// <summary>A damaged cache entry is not certified as the build's output: the texture is encoded again, the build
    /// and its manifest carry the fresh bytes, and the cache holds them for the next build (#349).</summary>
    [Test]
    public async Task a_corrupt_cache_entry_is_encoded_again_rather_than_shipped()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        var encoder = new CheckingEncoder();
        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Succeeded).IsTrue();
        var good = fileSystem.ReadAllBytes("/game/build/textures/fire.ktx2");
        var entry = fileSystem.EnumerateFiles("/game/.editor/cache/ktx2", "*.ktx2").Single();
        fileSystem.WriteAllBytes(entry, [0xDE, 0xAD]);
        fileSystem.DeleteDirectory("/game/build", isRecursive: true);

        await Assert.That(new BuildRunner(fileSystem, s_layout, encoder).Run().Succeeded).IsTrue();

        await Assert.That(encoder.Encodes).IsEqualTo(2);
        await Assert.That(fileSystem.ReadAllBytes("/game/build/textures/fire.ktx2")).IsEquivalentTo(good, CollectionOrdering.Matching);
        await Assert.That(fileSystem.ReadAllText("/game/build/manifest.json")).Contains("\"path\": \"textures/fire.ktx2\"");
        await Assert.That(fileSystem.ReadAllBytes(entry)).IsEquivalentTo(good, CollectionOrdering.Matching);
    }

    // the tree holds exactly what the build produced (#201, #202)

    [Test]
    public async Task the_output_of_a_deleted_source_is_swept()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        fileSystem.DeleteFile("/game/assets/audio/crate.bnk");
        fileSystem.DeleteFile("/game/assets/audio/crate.bnk.meta");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        await Assert.That(fileSystem.FileExists("/game/build/audio/crate.bnk")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/build/audio/init.bnk")).IsTrue();
        await Assert.That(fileSystem.ReadAllText("/game/build/manifest.json")).DoesNotContain("crate.glb");
    }

    /// <summary>ShiningPie's play tree held both <c>box.prefab</c> and <c>box.toml</c> after the play-target extension policy changed; the runtime dispatches on extension.</summary>
    [Test]
    public async Task an_output_under_a_retired_naming_policy_is_swept()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteCanonicalDocument(fileSystem, "/game/assets/levels/box.prefab");
        fileSystem.CreateDirectory("/game/.editor/play/levels");
        fileSystem.CreateDirectory("/game/.editor/play/models");
        fileSystem.WriteAllText("/game/.editor/play/levels/box.toml", "stale");
        fileSystem.WriteAllBytes("/game/.editor/play/models/x.glb.0123.partial", [1]);

        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run(null, ProjectOutputTarget.Play).Succeeded).IsTrue();

        await Assert.That(fileSystem.FileExists("/game/.editor/play/levels/box.prefab")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/levels/box.toml")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/.editor/play/models/x.glb.0123.partial")).IsFalse();
    }

    /// <summary>
    /// ShiningPie renamed <c>assets/Models</c> to <c>assets/models</c>. Where the filesystem folds
    /// case the rebuild wrote into the directory that already existed, the manifest recorded the
    /// new spelling, and the sweep then deleted every file that same build had just produced —
    /// leaving a tree whose manifest named 86 assets that were not there.
    /// </summary>
    [Test]
    public async Task a_case_only_rename_respells_the_tree_instead_of_sweeping_it()
    {
        using var memory = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(memory, "/game/assets/Audio/crate.bnk");
        using var fileSystem = new CaseFoldingFileSystem(memory);
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();
        await Assert.That(memory.FileExists("/game/build/Audio/crate.bnk")).IsTrue();

        // The rename an author makes in assets/ — which a folding filesystem cannot carry into the
        // build tree by writing, because the old directory answers to the new name.
        memory.MoveDirectory("/game/assets/Audio", "/game/assets/audio");

        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        await Assert.That(memory.FileExists("/game/build/audio/crate.bnk")).IsTrue();
        await Assert.That(memory.DirectoryExists("/game/build/Audio")).IsFalse();
        await Assert.That(memory.ReadAllText("/game/build/manifest.json")).Contains("\"path\": \"audio/crate.bnk\"");
    }

    /// <summary>A file's own spelling folds exactly as a directory's does, and a reused output is never rewritten — so nothing but the rename puts it right.</summary>
    [Test]
    public async Task a_case_only_rename_of_a_file_respells_its_output()
    {
        using var memory = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(memory, "/game/assets/audio/Crate.bnk");
        using var fileSystem = new CaseFoldingFileSystem(memory);
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        memory.MoveFile("/game/assets/audio/Crate.bnk", "/game/assets/audio/crate.bnk");
        memory.MoveFile("/game/assets/audio/Crate.bnk.meta", "/game/assets/audio/crate.bnk.meta");

        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        await Assert.That(memory.FileExists("/game/build/audio/crate.bnk")).IsTrue();
        await Assert.That(memory.FileExists("/game/build/audio/Crate.bnk")).IsFalse();
    }

    /// <summary>
    /// Every other case-rename test here renames at depth one, where respelling the top entry is
    /// the whole job; this one fails unless every level is walked. It deliberately does NOT pin an
    /// order — where the filesystem folds case there is nothing to pin, because a child renames
    /// through its parent's new spelling while the parent still carries the old one.
    /// </summary>
    [Test]
    public async Task a_rename_several_levels_deep_respells_every_level()
    {
        using var memory = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(memory, "/game/assets/Kits/Roads/crate.bnk");
        using var fileSystem = new CaseFoldingFileSystem(memory);
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();
        await Assert.That(memory.FileExists("/game/build/Kits/Roads/crate.bnk")).IsTrue();

        memory.MoveDirectory("/game/assets/Kits", "/game/assets/kits");
        memory.MoveDirectory("/game/assets/kits/Roads", "/game/assets/kits/roads");

        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        await Assert.That(memory.FileExists("/game/build/kits/roads/crate.bnk")).IsTrue();
        await Assert.That(memory.DirectoryExists("/game/build/Kits")).IsFalse();
    }

    /// <summary>Respell runs on every build on a folding filesystem, so what it does to a tree that is ALREADY right is the common case, and nothing else here would notice it renaming.</summary>
    [Test]
    public async Task a_tree_already_spelled_right_is_left_alone()
    {
        using var memory = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(memory, "/game/assets/audio/crate.bnk");
        using var fileSystem = new CaseFoldingFileSystem(memory);
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        var log = new CollectingLogger();
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder(), log).Run().Succeeded).IsTrue();

        await Assert.That(log.Messages.Any(message => message.StartsWith("respelled:", StringComparison.Ordinal))).IsFalse();
        await Assert.That(memory.FileExists("/game/build/audio/crate.bnk")).IsTrue();
    }

    /// <summary>The other half of the claim: where the filesystem tells the spellings apart they are two files, and the one no source produces is stale like any other.</summary>
    [Test]
    public async Task a_tree_that_tells_spellings_apart_still_sweeps_the_old_one()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();
        fileSystem.CreateDirectory("/game/build/Audio");
        fileSystem.WriteAllText("/game/build/Audio/crate.bnk", "left by the old spelling");

        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        await Assert.That(fileSystem.FileExists("/game/build/Audio/crate.bnk")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/build/audio/crate.bnk")).IsTrue();
    }

    [Test]
    public async Task a_failed_build_does_not_sweep()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();
        fileSystem.WriteAllText("/game/build/stray.txt", "left by an older policy");

        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder { Fail = true }).Run().Succeeded).IsFalse();

        // Nothing is decided about a tree the build did not finish.
        await Assert.That(fileSystem.FileExists("/game/build/stray.txt")).IsTrue();
    }

    [Test]
    public async Task a_truncated_output_is_rebuilt()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        fileSystem.WriteAllBytes("/game/build/audio/crate.bnk", [1]);
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        await Assert.That(fileSystem.ReadAllBytes("/game/build/audio/crate.bnk")).IsEquivalentTo(new byte[] { 1, 2, 3 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_failed_build_leaves_no_manifest_from_the_previous_one()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/crate.bnk");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/manifest.json")).IsTrue();

        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder { Fail = true }).Run().Succeeded).IsFalse();

        // The tree now holds outputs the old manifest never described; no manifest is the
        // honest state, and the next successful build writes a true one.
        await Assert.That(fileSystem.FileExists("/game/build/manifest.json")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/build/audio/crate.bnk")).IsTrue();
    }

    [Test]
    public async Task two_sources_landing_on_one_output_fail_naming_both()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.jpg");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Count).IsEqualTo(1);
        await Assert.That(result.Errors[0]).Contains("textures/fire.jpg");
        await Assert.That(result.Errors[0]).Contains("textures/fire.png");
        await Assert.That(result.Errors[0]).Contains("textures/fire.ktx2");
    }

    [Test]
    public async Task a_collision_with_a_reused_output_is_still_a_collision()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.png");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run().Succeeded).IsTrue();

        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/fire.jpg");
        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("textures/fire.ktx2");
    }

    // references are case-exact and stay inside assets/ (#202)

    [Test]
    public async Task a_reference_with_the_wrong_case_is_refused_naming_the_real_file()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/textures/Rust.png");
        fileSystem.WriteAllBytes("/game/assets/models/crate.glb", MakeGlb("""{"images":[{"uri":"../textures/rust.png","mimeType":"image/png"}]}"""));
        ProjectVerifierTests.Mint(fileSystem, "/game/assets/models/crate.glb");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("'textures/Rust.png' does");
        await Assert.That(result.Errors[0]).Contains("case-exact");
    }

    [Test]
    public async Task a_material_bakes_its_texture_slot_to_the_ktx2_where_the_texture_now_lives()
    {
        // The reference's path is stale (the texture moved in Finder); the guid resolves it, and
        // the baked material names the KTX2 the texture step writes at the texture's real place.
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.CreateDirectory("/game/assets/textures/ground");
        fileSystem.WriteAllBytes("/game/assets/textures/ground/grass.png", [1]);
        var grass = ProjectVerifierTests.Mint(fileSystem, "/game/assets/textures/ground/grass.png");
        ProjectVerifierTests.WriteDocument(fileSystem, "/game/assets/materials/grass.material",
            $"Name = \"grass\"\nBaseColorTexture = {{ guid = \"{grass}\", path = \"textures/grass.png\" }}\n");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/build/materials/grass.material")).IsTrue();
        await Assert.That(fileSystem.ReadAllText("/game/build/materials/grass.material")).Contains("BaseColorTexture = \"textures/ground/grass.ktx2\"");
    }

    [Test]
    public async Task a_material_naming_a_texture_nobody_carries_fails_the_build_by_name()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.WriteDocument(fileSystem, "/game/assets/materials/grass.material",
            "BaseColorTexture = { guid = \"11111111-2222-4333-8444-555555555555\", path = \"textures/grass.png\" }\n");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Any(e => e.Contains("grass.material") && e.Contains("no asset under assets/ carries"))).IsTrue();
    }

    /// <summary>A malformed texture guid fails the build by slot instead of baking the material without that texture (#349).</summary>
    [Test]
    public async Task a_material_with_a_malformed_texture_guid_fails_the_build_by_slot()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.CreateDirectory("/game/assets/textures");
        fileSystem.WriteAllBytes("/game/assets/textures/grass.png", [1]);
        ProjectVerifierTests.Mint(fileSystem, "/game/assets/textures/grass.png");
        ProjectVerifierTests.WriteDocument(fileSystem, "/game/assets/materials/grass.material",
            "Name = \"grass\"\nBaseColorTexture = { guid = \"1111-not-a-guid\", path = \"textures/grass.png\" }\n");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Any(e => e.Contains("grass.material") && e.Contains("BaseColorTexture"))).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/materials/grass.material")).IsFalse();
    }

    [Test]
    public async Task a_reference_escaping_assets_is_refused()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.CreateDirectory("/game/textures");
        fileSystem.WriteAllBytes("/game/textures/rust.png", [1]);
        fileSystem.WriteAllBytes("/game/assets/models/crate.glb", MakeGlb("""{"images":[{"uri":"../../textures/rust.png","mimeType":"image/png"}]}"""));
        ProjectVerifierTests.Mint(fileSystem, "/game/assets/models/crate.glb");

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("outside assets/");
    }

    // the build survives its importers (#203)

    private sealed class ThrowingImporter : IAssetImporter
    {
        public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".glb");

        public string Name => "throwing";

        public bool RecordsIdentity => true;

        public bool Import(ImportContext context, List<string> errors)
        {
            if (!context.HasExtension(".glb")) return false;
            throw new IOException("the file is still being written");
        }
    }

    [Test]
    public async Task an_importer_that_throws_costs_one_asset_not_the_build()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb", [.. AssetImporters.All, new ThrowingImporter()]);
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk");

        var result = new BuildRunner(
            fileSystem, s_layout, new FakeEncoder(), importers: [.. AssetImporters.All, new ThrowingImporter()]).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Count).IsEqualTo(1);
        await Assert.That(result.Errors[0]).Contains("models/crate.glb");
        await Assert.That(result.Errors[0]).Contains("IOException");
        await Assert.That(result.Errors[0]).Contains("still being written");
        await Assert.That(fileSystem.FileExists("/game/build/audio/init.bnk")).IsTrue();
    }

    [Test]
    public async Task an_importer_cannot_write_into_assets()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        
        var writer = new SourceWritingImporter();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/models/crate.glb", [.. AssetImporters.All, writer]);

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: [.. AssetImporters.All, writer]).Run();

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors[0]).Contains("read-only");
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.glb.side")).IsFalse();
    }

    private sealed class SourceWritingImporter : IAssetImporter
    {
        public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".glb");

        public string Name => "writer";

        public bool RecordsIdentity => true;

        public bool Import(ImportContext context, List<string> errors)
        {
            if (!context.HasExtension(".glb")) return false;
            context.FileSystem.WriteAllBytes(context.Asset.FullName + ".side", [1]);
            return true;
        }
    }

    /// <summary>An importer reads a companion file that may not exist and swallows the miss; the miss is still an input.</summary>
    private sealed class OptionalCompanionImporter : IAssetImporter
    {
        public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".bnk");

        public string Name => "companion";

        public bool RecordsIdentity => true;

        public bool Import(ImportContext context, List<string> errors)
        {
            if (!context.HasExtension(".bnk")) return false;

            byte[] companion;
            try
            {
                companion = context.FileSystem.ReadAllBytes(context.Asset.FullName + ".txt");
            }
            catch (FileNotFoundException)
            {
                companion = [];
            }

            context.Output.WriteAllBytes("/" + context.Source, [.. context.FileSystem.ReadAllBytes(context.Asset), .. companion]);
            return true;
        }
    }

    [Test]
    public async Task a_read_that_missed_is_recorded_so_the_file_appearing_rebuilds()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        IReadOnlyList<IAssetImporter> chain = [.. AssetImporters.All, new OptionalCompanionImporter()];
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk", chain);
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: chain).Run().Succeeded).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/build/audio/init.bnk")).IsEquivalentTo(new byte[] { 1, 2, 3 }, CollectionOrdering.Matching);

        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk.txt");
        await Assert.That(new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: chain).Run().Succeeded).IsTrue();

        await Assert.That(fileSystem.ReadAllBytes("/game/build/audio/init.bnk")).IsEquivalentTo(new byte[] { 1, 2, 3, 1, 2, 3 }, CollectionOrdering.Matching);
    }

    /// <summary>Writes the source's bytes followed by a stamp byte: an importer whose output a code or
    /// tool change alters while the source stays the same.</summary>
    private class StampingImporter(byte stamp, string signature = "") : IAssetImporter
    {
        public int Imports { get; private set; }

        public string Name => "stamp";

        public bool RecordsIdentity => true;

        public string CacheSignature => signature;

        public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".bnk");

        public bool Import(ImportContext context, List<string> errors)
        {
            if (!context.HasExtension(".bnk")) return false;
            Imports++;
            context.Output.WriteAllBytes("/" + context.Source, [.. context.FileSystem.ReadAllBytes(context.Asset), stamp]);
            return true;
        }
    }

    /// <summary>The same importer name with another implementation: what a game's importer becomes
    /// after an edit, here as a second type because one test assembly cannot be recompiled.</summary>
    private sealed class RewrittenStampingImporter() : StampingImporter(9);

    private static BuildResult BuildWith(MemoryFileSystem fileSystem, IAssetImporter importer) =>
        new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: [.. AssetImporters.All, importer]).Run();

    [Test]
    public async Task an_unchanged_source_rebuilds_when_its_importer_implementation_changes()
    {
        // #299: reuse keyed only on inputs replayed what the previous implementation wrote.
        using var fileSystem = ProjectVerifierTests.CreateProject();
        var original = new StampingImporter(1);
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk", [.. AssetImporters.All, original]);
        await Assert.That(BuildWith(fileSystem, original).Succeeded).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/build/audio/init.bnk")[^1]).IsEqualTo((byte)1);

        // Same importer, same inputs: reused, not imported again.
        var same = new StampingImporter(1);
        await Assert.That(BuildWith(fileSystem, same).Succeeded).IsTrue();
        await Assert.That(same.Imports).IsEqualTo(0);

        var rewritten = new RewrittenStampingImporter();
        await Assert.That(BuildWith(fileSystem, rewritten).Succeeded).IsTrue();
        await Assert.That(rewritten.Imports).IsEqualTo(1);
        await Assert.That(fileSystem.ReadAllBytes("/game/build/audio/init.bnk")[^1]).IsEqualTo((byte)9);
    }

    [Test]
    public async Task a_changed_cache_signature_rebuilds_and_an_undeclared_change_is_reused()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        var toolOne = new StampingImporter(1, "tool 1.0");
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk", [.. AssetImporters.All, toolOne]);
        await Assert.That(BuildWith(fileSystem, toolOne).Succeeded).IsTrue();

        var toolTwo = new StampingImporter(2, "tool 2.0");
        await Assert.That(BuildWith(fileSystem, toolTwo).Succeeded).IsTrue();
        await Assert.That(toolTwo.Imports).IsEqualTo(1);
        await Assert.That(fileSystem.ReadAllBytes("/game/build/audio/init.bnk")[^1]).IsEqualTo((byte)2);

        // Signatures are hashed into the key, so separators in one cannot alias another chain.
        var separators = new StampingImporter(4, "tool 2.0;x:y");
        await Assert.That(BuildWith(fileSystem, separators).Succeeded).IsTrue();
        await Assert.That(separators.Imports).IsEqualTo(1);
        await Assert.That(BuildWith(fileSystem, new StampingImporter(2, "tool 2.0")).Succeeded).IsTrue();

        // The documented limit: output that changes with something the importer neither reads
        // through the observed filesystem nor declares is reused as it was.
        var undeclared = new StampingImporter(3, "tool 2.0");
        await Assert.That(BuildWith(fileSystem, undeclared).Succeeded).IsTrue();
        await Assert.That(undeclared.Imports).IsEqualTo(0);
        await Assert.That(fileSystem.ReadAllBytes("/game/build/audio/init.bnk")[^1]).IsEqualTo((byte)2);
    }

    /// <summary>An importer whose signature is an external tool's answer, asked only of a build that holds its kind.</summary>
    private sealed class ToolImporter(Func<string> toolVersion) : IAssetImporter
    {
        public int Imports { get; private set; }

        public string Name => "tool";

        public bool RecordsIdentity => true;

        public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".tool");

        public string CacheSignatureFor(CacheSignatureContext context) =>
            context.Sources.Any(path => path.GetExtensionWithDot() == ".tool") ? toolVersion() : "";

        public bool Import(ImportContext context, List<string> errors)
        {
            if (!context.HasExtension(".tool")) return false;
            Imports++;
            context.Output.WriteAllBytes("/" + context.Source, context.FileSystem.ReadAllBytes(context.Asset));
            return true;
        }
    }

    [Test]
    public async Task a_signature_is_stated_only_for_a_build_that_holds_what_it_shapes()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject(ignore: ["scratch.tool"]);
        var asked = 0;
        var version = "tool 1.0";
        var importer = new ToolImporter(() =>
        {
            asked++;
            return version;
        });
        IReadOnlyList<IAssetImporter> chain = [.. AssetImporters.All, importer];
        BuildResult Build() => new BuildRunner(fileSystem, s_layout, new FakeEncoder(), importers: chain).Run();
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk", chain);
        fileSystem.WriteAllBytes("/game/assets/audio/scratch.tool", [0]);

        await Assert.That(Build().Succeeded).IsTrue();
        await Assert.That(asked).IsEqualTo(0);

        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/data/level.tool", chain);
        await Assert.That(Build().Succeeded).IsTrue();
        await Assert.That(Build().Succeeded).IsTrue();
        await Assert.That(asked).IsEqualTo(2);
        await Assert.That(importer.Imports).IsEqualTo(1);

        version = "tool 2.0";
        await Assert.That(Build().Succeeded).IsTrue();
        await Assert.That(importer.Imports).IsEqualTo(2);
    }

    [Test]
    public async Task an_ignored_file_under_assets_is_neither_verified_nor_built()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject(ignore: [".DS_Store", "*.tmp"]);
        ProjectVerifierTests.AddAssetWithSidecar(fileSystem, "/game/assets/audio/init.bnk");
        fileSystem.WriteAllBytes("/game/assets/audio/.DS_Store", [0]);
        fileSystem.WriteAllBytes("/game/assets/audio/init.bnk.tmp", [0]);

        var result = new BuildRunner(fileSystem, s_layout, new FakeEncoder()).Run();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.AssetCount).IsEqualTo(1);
        await Assert.That(fileSystem.FileExists("/game/build/audio/.DS_Store")).IsFalse();
    }

    internal static byte[] EmbeddedImageGlb(byte[] image, string name)
    {
        var gltf = new System.Text.Json.Nodes.JsonObject
        {
            ["asset"] = new System.Text.Json.Nodes.JsonObject { ["version"] = "2.0" },
            ["images"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["name"] = name, ["mimeType"] = "image/png", ["bufferView"] = 0 }),
            ["textures"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["source"] = 0 }),
            ["bufferViews"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["buffer"] = 0, ["byteOffset"] = 0, ["byteLength"] = image.Length }),
            ["buffers"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["byteLength"] = image.Length }),
        };
        return GlbBinary.Write(gltf, image);
    }

    private static byte[] MakeGlb(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var padded = payload.Length % 4 == 0 ? payload : [.. payload, .. new byte[4 - payload.Length % 4].Select(_ => (byte)' ')];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0x46546C67u);
        writer.Write(2u);
        writer.Write(12 + 8 + padded.Length);
        writer.Write(padded.Length);
        writer.Write(0x4E4F534Au);
        writer.Write(padded);
        writer.Flush();
        return stream.ToArray();
    }
}
