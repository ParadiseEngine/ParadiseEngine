using TUnit.Assertions.Enums;
using System.Text.Json.Nodes;

using Paradise.Assets.Documents;
using Paradise.Assets.Gltf.Test;
using Paradise.Assets.Project;
using Paradise.Authoring;

using Zio;
using Zio.FileSystems;

namespace Paradise.Assets.Pipeline.Test;

/// <summary>
/// `extract` turns a GLB into authored assets once and keeps them in step afterwards: what it
/// writes, what it never overwrites, how it tells a re-export from an edit, and the prefab that
/// wires the result together.
/// </summary>
public class AssetExtractorTests
{
    private static string ClipName(byte[] archive)
    {
        using var clip = Paradise.Animation.OzzArchive.ReadAnimation(archive);
        return clip.Value.Name.ToString();
    }

    private static readonly AssetProjectLayout s_layout = new("/game");

    private const string Glb = "/game/assets/models/crate.glb";

    private static readonly byte[] s_png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private const string Schema = """
        {"version":3,"components":[
          {"id":"edee8bd8-9321-47db-819d-9bdadf010be4","type":"Game.StaticMesh","displayName":"Mesh","fields":[{"name":"Mesh","type":"string","authoredBy":"mesh"}]},
          {"id":"195846ac-d5e5-49a2-8c98-62ac1914c000","type":"Game.SkinnedMesh","displayName":"Skinned","fields":[{"name":"Mesh","type":"string","authoredBy":"mesh"}]}
        ]}
        """;

    /// <summary>A crate: one embedded PNG, two materials (the first samples it), one clip on the mesh node.</summary>
    private static byte[] CrateGlb(float x = 0f, byte[]? png = null, string clip = "Bob", string[]? clips = null, double? metalRoughness = null)
    {
        var b = new GlbTestBuilder();
        var image = b.AddImage(png ?? s_png, "image/png");
        var texture = b.AddTexture(source: image);
        b.AddMaterial(new JsonObject { ["name"] = "wood", ["pbrMetallicRoughness"] = new JsonObject { ["baseColorTexture"] = new JsonObject { ["index"] = texture }, ["metallicFactor"] = 0.0 } });
        var metal = new JsonObject { ["metallicFactor"] = 1.0 };
        if (metalRoughness is { } roughness) metal["roughnessFactor"] = roughness;
        b.AddMaterial(new JsonObject { ["name"] = "metal", ["pbrMetallicRoughness"] = metal, ["alphaMode"] = "MASK", ["alphaCutoff"] = 0.4 });
        var position = b.AddFloatAccessor([x, 0f, 0f, x + 1f, 0f, 0f, x, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, material: 0), GlbTestBuilder.Primitive(position, material: 1));
        var node = b.AddNode(mesh: mesh, name: "Crate");
        var times = b.AddFloatAccessor([0f, 1f], "SCALAR");
        var values = b.AddFloatAccessor([0f, 0f, 0f, 0f, 2f, 0f], "VEC3");
        var bounce = b.AddFloatAccessor([0f, 0f, 0f, 0f, 4f, 0f], "VEC3");
        foreach (var (name, n) in (clips ?? [clip]).Select((name, n) => (name, n)))
        {
            // The first clip differs from the others, so two-clip fixtures can match by hash.
            b.AddAnimation(name, (node, "translation", times, n == 0 ? values : bounce, null));
        }
        b.SetSceneRoots(node);
        return b.Build();
    }

    /// <summary>One triangle skinned to a two-joint rig under a "Body" node: the smallest GLB with a skin.</summary>
    private static byte[] SkinnedCrateGlb()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var jointsView = b.AddBufferView(new byte[] { 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0 });
        var joints = b.AddAccessor(jointsView, GlbTestBuilder.UByte, "VEC4", 3);
        var weights = b.AddFloatAccessor([0.75f, 0.25f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f], "VEC4");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, joints: joints, weights: weights));
        var body = b.AddNode(mesh: mesh, skin: 0, name: "Body");
        var hip = b.AddNode(translation: [0f, 1f, 0f], name: "hip", children: [2]);
        b.AddNode(name: "knee");
        float[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        b.AddSkin([hip, 2], b.AddFloatAccessor([.. identity, .. identity], "MAT4"), name: "rig");
        b.SetSceneRoots(body, hip);
        return b.Build();
    }

    private static MemoryFileSystem Project(byte[]? glb = null, string? manifest = null)
    {
        var fileSystem = ProjectVerifierTests.CreateProject();
        if (manifest is not null) fileSystem.WriteAllText("/game/assets/project.toml", manifest);
        fileSystem.CreateDirectory("/game/.editor");
        fileSystem.WriteAllText("/game/.editor/authoring-schema.json", Schema);
        fileSystem.CreateDirectory("/game/assets/models");
        fileSystem.WriteAllBytes(Glb, glb ?? CrateGlb());
        ProjectVerifierTests.Mint(fileSystem, Glb);
        return fileSystem;
    }

    [Test]
    public async Task a_skinned_glb_mints_a_skinnedmesh_document_bound_to_its_skeleton()
    {
        // The GLB decides the kind. A rigged model's geometry document is a .skinnedmesh naming the
        // .skeleton minted beside it, by guid, so a prefab that references the mesh has, through
        // it, the one skeleton that can pose it.
        using var fileSystem = Project(SkinnedCrateGlb());

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.mesh")).IsFalse();
        var document = MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.skinnedmesh");
        await Assert.That(document.Slot).IsEqualTo(MeshSlot.SkinnedMesh);
        await Assert.That(document.Skeleton!.Path).IsEqualTo("models/crate.skeleton");
        await Assert.That(document.Skeleton.Guid).IsEqualTo(SidecarMeta.Load(fileSystem, "/game/assets/models/crate.skeleton.meta").Guid);
        var extraction = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta"));
        await Assert.That(extraction.Mesh!.Path).IsEqualTo("models/crate.skinnedmesh");

        // The generated prefab references the skinned document through the schema's skinned component.
        await Assert.That(fileSystem.ReadAllText("/game/assets/models/crate.prefab")).Contains("models/crate.skinnedmesh");

        var findings = ProjectVerifier.Verify(fileSystem, s_layout);
        await Assert.That(findings.Where(f => f.Severity == VerifySeverity.Error)).IsEmpty();
    }

    [Test]
    public async Task re_extraction_keeps_a_skinned_mesh_bound_to_another_models_skeleton()
    {
        // Sharing a skeleton is opt-in by pointing the document at it; the tool-owned document
        // must not snap back to the skeleton minted beside it on the next drain.
        using var fileSystem = Project(SkinnedCrateGlb());
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        fileSystem.CreateDirectory("/game/assets/rigs");
        fileSystem.WriteAllBytes("/game/assets/rigs/avatar.glb", SkinnedCrateGlb());
        var avatar = new AssetReference(ProjectVerifierTests.Mint(fileSystem, "/game/assets/rigs/avatar.glb"), "rigs/avatar.glb");
        fileSystem.WriteAllBytes("/game/assets/rigs/avatar.skeleton", new MeshReferenceDocument(avatar, MeshSlot.Skeleton).WriteBytes());
        var shared = new AssetReference(ProjectVerifierTests.Mint(fileSystem, "/game/assets/rigs/avatar.skeleton"), "rigs/avatar.skeleton");
        const string skinned = "/game/assets/models/crate.skinnedmesh";
        fileSystem.WriteAllBytes(skinned, (MeshReferenceDocument.Load(fileSystem, skinned) with { Skeleton = shared }).WriteBytes());

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(MeshReferenceDocument.Load(fileSystem, skinned).Skeleton).IsEqualTo(shared);
    }

    [Test]
    public async Task a_recorded_mesh_document_of_the_wrong_kind_is_replaced_when_the_glb_gains_a_rig()
    {
        // A tree from before skinned meshes were their own kind, or a rig added in the DCC: the
        // stale .mesh is removed rather than left to cook a blob that says nothing of its skeleton.
        using var fileSystem = Project();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.mesh")).IsTrue();

        fileSystem.WriteAllBytes(Glb, SkinnedCrateGlb());
        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.mesh")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.mesh.meta")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.skinnedmesh")).IsTrue();
        await Assert.That(result.Written.Any(w => w.Path.EndsWith("crate.mesh") && w.Note!.Contains("removed"))).IsTrue();
    }

    [Test]
    public async Task everything_the_glb_embeds_becomes_an_authored_asset_beside_it_and_the_glb_is_left_as_it_was()
    {
        using var fileSystem = Project();
        var glb = fileSystem.ReadAllBytes(Glb);

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        foreach (var expected in new[] { "crate.mesh", "crate.skeleton", "crate.Bob.anim", "crate.wood.material", "crate.metal.material", "crate_0.png", "crate.prefab" })
        {
            await Assert.That(fileSystem.FileExists("/game/assets/models/" + expected)).IsTrue().Because(expected);
            await Assert.That(fileSystem.FileExists("/game/assets/models/" + expected + ".meta")).IsTrue().Because(expected + ".meta");
        }

        // The mesh, skeleton and clip are documents naming the GLB; the build cooks the blobs.
        var meshDocument = MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.mesh");
        await Assert.That(meshDocument.Slot).IsEqualTo(MeshSlot.Mesh);
        await Assert.That(meshDocument.Source.Guid).IsEqualTo(SidecarMeta.Load(fileSystem, Glb + ".meta").Guid);
        var clipDocument = MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.Bob.anim");
        await Assert.That(clipDocument with { Hash = null }).IsEqualTo(new MeshReferenceDocument(meshDocument.Source, MeshSlot.Clip, "Bob", 0));
        await Assert.That(clipDocument.Hash).IsNotNull();

        // The image became a file and the GLB still embeds it: the source is the DCC's, never written.
        await Assert.That(fileSystem.ReadAllBytes(Glb)).IsEquivalentTo(glb, CollectionOrdering.Matching);
        await Assert.That(result.Written.Select(w => w.Path)).DoesNotContain("models/crate.glb");
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(s_png, CollectionOrdering.Matching);

        // The material samples the extracted texture by identity, through the record, and knows nothing of the GLB.
        var wood = MaterialDocument.Load(fileSystem, "/game/assets/models/crate.wood.material");
        var png = SidecarMeta.Load(fileSystem, "/game/assets/models/crate_0.png.meta").Guid;
        await Assert.That(MaterialDocument.References(wood).Single().Reference.Guid).IsEqualTo(png);
        await Assert.That(wood.Value("MetallicFactor")).IsEqualTo(0.0);
        var metal = MaterialDocument.Load(fileSystem, "/game/assets/models/crate.metal.material");
        await Assert.That(metal.Value("AlphaMode")).IsEqualTo("Mask");
        await Assert.That(MaterialDocument.References(metal)).IsEmpty();

        // The tree verifies clean and builds: the GLB is extracted, every reference resolves.
        await Assert.That(ProjectVerifier.Verify(fileSystem, s_layout)).IsEmpty();
        await Assert.That(new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run().Errors).IsEmpty();
        await Assert.That(fileSystem.ReadAllBytes(Glb)).IsEquivalentTo(glb, CollectionOrdering.Matching);
    }

    [Test]
    public async Task an_animation_only_glb_extracts_its_skeleton_and_clips_and_nothing_to_draw()
    {
        // A rig and a clip with no mesh — what a BVH converts to. There is nothing to draw, so no
        // mesh document and no prefab, and that is the whole extraction rather than a failure.
        var b = new GlbTestBuilder();
        var hip = b.AddNode(name: "hip", children: [1]);
        b.AddNode(translation: [0f, 1f, 0f], name: "knee");
        var times = b.AddFloatAccessor([0f, 1f], "SCALAR");
        var turns = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0.7071068f, 0.7071068f], "VEC4");
        b.AddAnimation("Walk", (1, "rotation", times, turns, null));
        b.SetSceneRoots(hip);
        using var fileSystem = Project(b.Build());

        await Assert.That(new GlbImporter().HasParts(fileSystem, Glb)).IsTrue();
        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(result.Warnings).IsEmpty();
        await Assert.That(fileSystem.EnumerateFiles("/game/assets/models").Where(path => !SidecarMeta.IsSidecarPath(path)).Select(path => path.GetName()).Order(StringComparer.Ordinal))
            .IsEquivalentTo(["crate.Walk.anim", "crate.glb", "crate.skeleton"], CollectionOrdering.Matching);
        var extraction = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta"));
        await Assert.That(extraction.Mesh).IsNull();
        await Assert.That(extraction.Skeleton!.Path).IsEqualTo("models/crate.skeleton");

        await Assert.That(ProjectVerifier.Verify(fileSystem, s_layout)).IsEmpty();
        var build = new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run();
        await Assert.That(build.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.skeleton")).IsTrue();
        await Assert.That(ClipName(fileSystem.ReadAllBytes("/game/build/models/crate.Walk.anim"))).IsEqualTo("Walk");
    }

    /// <summary>
    /// The seed exists to give a newly imported mesh somewhere to be placed from, so a mesh that is
    /// already placed does not want one. This is what replaced the prefab back-reference the sidecar
    /// used to carry (#256): the question is asked of the reference graph, so it covers a prefab
    /// moved out of the way and a hand-authored document that adopted the mesh, which a recorded
    /// link only ever answered for the first.
    /// </summary>
    [Test]
    public async Task no_second_prefab_is_seeded_when_the_mesh_is_already_placed()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.prefab")).IsTrue();

        // Moved out of the extractor's way, still referencing the mesh — the case a recorded
        // `[glb] prefab` used to catch.
        fileSystem.CreateDirectory("/game/assets/props");
        fileSystem.MoveFile("/game/assets/models/crate.prefab", "/game/assets/props/crate.prefab");
        fileSystem.MoveFile("/game/assets/models/crate.prefab.meta", "/game/assets/props/crate.prefab.meta");

        AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.prefab")).IsFalse();
        await Assert.That(fileSystem.FileExists("/game/assets/props/crate.prefab")).IsTrue();
    }

    /// <summary>Deleting the seed and every reference to the mesh puts the model back where it started, so the next extract seeds it again — the flip side of the test above.</summary>
    [Test]
    public async Task the_seed_returns_once_nothing_references_the_mesh()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        fileSystem.DeleteFile("/game/assets/models/crate.prefab");
        fileSystem.DeleteFile("/game/assets/models/crate.prefab.meta");

        AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.prefab")).IsTrue();
    }

    [Test]
    public async Task the_prefab_names_the_mesh_component_and_binds_slots_in_primitive_order()
    {
        using var fileSystem = Project();

        AssetExtractor.Extract(fileSystem, s_layout, Glb);

        var prefab = PrefabDocumentSerializer.Load(fileSystem, "/game/assets/models/crate.prefab");
        var root = prefab.Root;
        await Assert.That(root.Name).IsEqualTo("crate");
        // A seed, not a projection: nothing on the root records the GLB it came from (#256).
        await Assert.That(root.Meta!.Data.Select(entry => entry.Key)).IsEquivalentTo(new[] { "Guid", "Name" }, CollectionOrdering.Matching);
        var meshComponent = root.Component(Guid.Parse("edee8bd8-9321-47db-819d-9bdadf010be4"))!;
        await Assert.That(meshComponent.Type).IsEqualTo("Game.StaticMesh");
        var meshReference = (CanonicalInlineTable)meshComponent.Data.Value("Mesh")!;
        await Assert.That(meshReference.Value("path")).IsEqualTo("models/crate.mesh");
        var slots = (IReadOnlyList<object>)root.Component(ModelExtraction.MaterialsComponentId)!.Data.Value("Slots")!;
        await Assert.That(slots.Count).IsEqualTo(2);
        await Assert.That(((CanonicalInlineTable)slots[0]).Value("path")).IsEqualTo("models/crate.wood.material");
        await Assert.That(((CanonicalInlineTable)slots[1]).Value("path")).IsEqualTo("models/crate.metal.material");
    }

    [Test]
    public async Task a_second_run_writes_nothing_and_the_record_survives()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var before = fileSystem.ReadAllText(Glb + ".meta");

        var again = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(again.Errors).IsEmpty();
        await Assert.That(again.Written).IsEmpty();
        await Assert.That(again.Kept).Contains("models/crate.prefab");
        await Assert.That(fileSystem.ReadAllText(Glb + ".meta")).IsEqualTo(before);
        await Assert.That(GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Extracted).IsTrue();
    }

    [Test]
    public async Task a_re_exported_glb_changes_no_document_and_the_build_cooks_the_new_geometry()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var prefab = fileSystem.ReadAllText("/game/assets/models/crate.prefab");
        var mesh = fileSystem.ReadAllText("/game/assets/models/crate.mesh");
        fileSystem.WriteAllBytes(Glb, CrateGlb(x: 5f));

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        // The re-export embedded the same image again, so nothing is written at all.
        await Assert.That(result.Written).IsEmpty();
        await Assert.That(fileSystem.ReadAllText("/game/assets/models/crate.mesh")).IsEqualTo(mesh);
        await Assert.That(fileSystem.ReadAllText("/game/assets/models/crate.prefab")).IsEqualTo(prefab);

        var build = new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run();
        await Assert.That(build.Errors).IsEmpty();
        await Assert.That(Paradise.Assets.Mesh.MeshBlobFormat.Read(fileSystem.ReadAllBytes("/game/build/models/crate.mesh")).Vertices[0]).IsEqualTo(5f);
    }

    [Test]
    public async Task a_renamed_clip_updates_its_document_and_a_foreign_document_is_refused()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        fileSystem.WriteAllBytes(Glb, CrateGlb(clip: "Bounce"));

        var renamed = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(renamed.Errors).IsEmpty();
        // The document keeps its file (renaming is the author's, through mv) and now names the new clip.
        await Assert.That(renamed.Written.Single(w => w.Path.EndsWith(".anim")).Path).IsEqualTo("models/crate.Bob.anim");
        await Assert.That(MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.Bob.anim").Name).IsEqualTo("Bounce");

        // A document at the extraction path that names ANOTHER GLB is not this one's to overwrite.
        var other = new MeshReferenceDocument(new Paradise.Authoring.AssetReference(Guid.NewGuid(), "models/other.glb"), MeshSlot.Mesh);
        fileSystem.WriteAllBytes("/game/assets/models/crate.mesh", other.WriteBytes());
        var refused = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(refused.Errors.Single()).Contains("models/other.glb");
        await Assert.That(MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.mesh").Source.Path).IsEqualTo("models/other.glb");
        // The record still names the file, so it is followed on a move and the GLB still reads as minted.
        await Assert.That(GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Mesh!.Path).IsEqualTo("models/crate.mesh");
        var taken = AssetExtractor.Extract(fileSystem, s_layout, Glb, resolution: ConflictResolution.TakeSource);
        await Assert.That(taken.Errors).IsEmpty();
        await Assert.That(MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.mesh").Source.Path).IsEqualTo("models/crate.glb");
    }

    [Test]
    public async Task minting_after_a_re_export_records_every_clip_by_the_identity_its_document_carries()
    {
        // An existing inventory is refreshed for rewritten and newly minted documents, so both
        // enter the extraction record under the GUIDs their sidecars carry.
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var bob = SidecarMeta.Load(fileSystem, "/game/assets/models/crate.Bob.anim.meta").Guid;
        fileSystem.WriteAllBytes(Glb, CrateGlb(clips: ["Bounce", "Wave"]));
        var index = AssetIndex.Scan(fileSystem, s_layout.Assets);

        var minted = AssetExtractor.MintReferences(fileSystem, s_layout, Glb, index: index);

        await Assert.That(minted.Errors).IsEmpty();
        await Assert.That(MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.Bob.anim").Name).IsEqualTo("Bounce");
        await Assert.That(SidecarMeta.Load(fileSystem, "/game/assets/models/crate.Bob.anim.meta").Guid).IsEqualTo(bob);
        var wave = SidecarMeta.Load(fileSystem, "/game/assets/models/crate.Wave.anim.meta").Guid;
        var clips = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Clips;
        await Assert.That(clips.Select(clip => clip.Reference.Guid)).IsEquivalentTo([bob, wave]);
    }

    [Test]
    public async Task a_reordered_clip_keeps_its_document_and_a_renamed_one_is_found_by_its_hash()
    {
        using var fileSystem = Project(CrateGlb(clips: ["Walk", "Run"]));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var walk = SidecarMeta.Load(fileSystem, "/game/assets/models/crate.Walk.anim.meta").Guid;
        var run = SidecarMeta.Load(fileSystem, "/game/assets/models/crate.Run.anim.meta").Guid;

        // Swapped in the DCC: each document keeps its name and guid and learns its new index.
        fileSystem.WriteAllBytes(Glb, CrateGlb(clips: ["Run", "Walk"]));
        var reordered = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(reordered.Errors).IsEmpty();
        await Assert.That(reordered.Written.Where(w => w.Path.EndsWith(".anim")).All(w => w.Note!.Contains("reordered"))).IsTrue();
        var walkDocument = MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.Walk.anim");
        await Assert.That(walkDocument.Name).IsEqualTo("Walk");
        await Assert.That(walkDocument.Index).IsEqualTo(1);
        await Assert.That(SidecarMeta.Load(fileSystem, "/game/assets/models/crate.Walk.anim.meta").Guid).IsEqualTo(walk);
        await Assert.That(fileSystem.EnumerateFiles("/game/assets/models", "*.anim").Count()).IsEqualTo(2);

        // The build agrees with the documents: Walk's blob is the Walk clip, whatever its index.
        var build = new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run();
        await Assert.That(build.Errors).IsEmpty();
        await Assert.That(ClipName(fileSystem.ReadAllBytes("/game/build/models/crate.Walk.anim"))).IsEqualTo("Walk");

        // Renamed in the DCC with the same data: the hash finds it, the document follows the name.
        fileSystem.WriteAllBytes(Glb, CrateGlb(clips: ["Run", "Stride"]));
        var renamed = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(renamed.Errors).IsEmpty();
        await Assert.That(renamed.Written.Single(w => w.Path.EndsWith(".anim")).Note).Contains("from 'Walk'");
        await Assert.That(MeshReferenceDocument.Load(fileSystem, "/game/assets/models/crate.Walk.anim").Name).IsEqualTo("Stride");
        await Assert.That(SidecarMeta.Load(fileSystem, "/game/assets/models/crate.Walk.anim.meta").Guid).IsEqualTo(walk);
        await Assert.That(SidecarMeta.Load(fileSystem, "/game/assets/models/crate.Run.anim.meta").Guid).IsEqualTo(run);
    }

    [Test]
    public async Task a_re_exported_texture_is_re_extracted_not_kept()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        byte[] repainted = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9, 9, 9];
        fileSystem.WriteAllBytes(Glb, CrateGlb(png: repainted));

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(result.Written.Any(w => w.Path == "models/crate_0.png" && w.Note!.Contains("re-extracted"))).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(repainted, CollectionOrdering.Matching);
        var recorded = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta"));
        await Assert.That(recorded.Images.Single().Name).IsEqualTo("images[0]");
        await Assert.That(recorded.Images.Single().Entry.Reference.Path).IsEqualTo("models/crate_0.png");
    }

    [Test]
    public async Task a_file_this_verb_did_not_write_is_adopted_only_when_it_holds_the_glbs_own_bytes()
    {
        using var fileSystem = Project();
        // Another GLB's texture (or the author's) already sits where this one extracts to.
        fileSystem.WriteAllBytes("/game/assets/models/crate_0.png", [0xFF, 0xFF]);
        ProjectVerifierTests.Mint(fileSystem, "/game/assets/models/crate_0.png");

        var refused = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Errors.Any(e => e.Contains("crate_0.png") && e.Contains("--take-source"))).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(new byte[] { 0xFF, 0xFF }, CollectionOrdering.Matching);
        // Nothing was recorded for pixels that are not the GLB's own.
        await Assert.That(GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Images).IsEmpty();

        var taken = AssetExtractor.Extract(fileSystem, s_layout, Glb, resolution: ConflictResolution.TakeSource);
        await Assert.That(taken.Succeeded).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(s_png, CollectionOrdering.Matching);

        // A file that already holds what the GLB extracts to is simply adopted.
        fileSystem.DeleteFile(Glb + ".meta");
        ProjectVerifierTests.Mint(fileSystem, Glb);
        fileSystem.WriteAllBytes(Glb, CrateGlb());
        var adopted = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(adopted.Errors.Where(e => e.Contains("crate_0.png"))).IsEmpty();
        await Assert.That(adopted.Kept.Any(k => k.StartsWith("models/crate_0.png") && k.Contains("adopted"))).IsTrue();
    }

    [Test]
    public async Task an_edited_image_is_a_warning_and_both_sides_changed_is_a_conflict_the_flags_resolve()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        byte[] painted = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7, 7, 7, 7];
        fileSystem.WriteAllBytes("/game/assets/models/crate_0.png", painted);

        // The GLB side is unchanged, so the file's edit is kept and named.
        var edited = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(edited.Errors).IsEmpty();
        await Assert.That(edited.Warnings.Any(w => w.Contains("crate_0.png") && w.Contains("--take-source"))).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(painted, CollectionOrdering.Matching);

        // Both sides move: the artist re-textures, and the file on disk is still the author's edit.
        byte[] repainted = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9, 9, 9];
        fileSystem.WriteAllBytes(Glb, CrateGlb(png: repainted));
        var conflict = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(conflict.Succeeded).IsFalse();
        await Assert.That(conflict.Errors.Any(e => e.Contains("crate_0.png") && e.Contains("--take-source"))).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(painted, CollectionOrdering.Matching);

        var resolved = AssetExtractor.Extract(fileSystem, s_layout, Glb, resolution: ConflictResolution.TakeSource);
        await Assert.That(resolved.Succeeded).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(repainted, CollectionOrdering.Matching);
    }

    [Test]
    public async Task an_edited_material_document_stands_and_the_glb_is_never_written()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var glb = fileSystem.ReadAllBytes(Glb);
        const string metal = "/game/assets/models/crate.metal.material";

        // The author edits 'metal'. The document stands: nothing is carried into the GLB.
        EditMaterial(fileSystem, metal, ("MetallicFactor", 0.25), ("MaterialKind", "lava"));
        var edited = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(edited.Errors).IsEmpty();
        await Assert.That(edited.Written).IsEmpty();
        await Assert.That(edited.Kept.Any(k => k.StartsWith("models/crate.metal.material") && k.Contains("edited"))).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes(Glb)).IsEquivalentTo(glb, CollectionOrdering.Matching);
        var settled = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(settled.Written).IsEmpty();
        await Assert.That(settled.Kept.Any(k => k.Contains("edited"))).IsFalse();
        await Assert.That(MaterialDocument.Load(fileSystem, metal).Value("MetallicFactor")).IsEqualTo(0.25);

        // The artist re-exports 'metal' while the document is as it was left: re-extracted.
        fileSystem.WriteAllBytes(Glb, CrateGlb(metalRoughness: 0.5));
        var reExported = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(reExported.Errors).IsEmpty();
        await Assert.That(reExported.Written.Any(w => w.Path == "models/crate.metal.material" && w.Note!.Contains("re-extracted"))).IsTrue();
        await Assert.That(MaterialDocument.Load(fileSystem, metal).Value("RoughnessFactor")).IsEqualTo(0.5);
        await Assert.That(MaterialDocument.Load(fileSystem, metal).Value("MaterialKind")).IsEqualTo("lava");

        // Both sides change: a conflict, which --take-document settles by keeping the document.
        EditMaterial(fileSystem, metal, ("MetallicFactor", 0.75));
        var reExport = CrateGlb(metalRoughness: 0.2);
        fileSystem.WriteAllBytes(Glb, reExport);
        var conflict = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(conflict.Succeeded).IsFalse();
        await Assert.That(conflict.Errors.Single()).Contains("crate.metal.material");
        var kept = AssetExtractor.Extract(fileSystem, s_layout, Glb, resolution: ConflictResolution.TakeDocument);
        await Assert.That(kept.Succeeded).IsTrue();
        await Assert.That(MaterialDocument.Load(fileSystem, metal).Value("MetallicFactor")).IsEqualTo(0.75);
        await Assert.That(fileSystem.ReadAllBytes(Glb)).IsEquivalentTo(reExport, CollectionOrdering.Matching);
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();

        // And again, settled the other way: --take-source takes the GLB's values into the document.
        EditMaterial(fileSystem, metal, ("MetallicFactor", 0.1));
        reExport = CrateGlb(metalRoughness: 0.3);
        fileSystem.WriteAllBytes(Glb, reExport);
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Succeeded).IsFalse();
        var taken = AssetExtractor.Extract(fileSystem, s_layout, Glb, resolution: ConflictResolution.TakeSource);
        await Assert.That(taken.Succeeded).IsTrue();
        await Assert.That(MaterialDocument.Load(fileSystem, metal).Value("MetallicFactor")).IsEqualTo(1.0);
        await Assert.That(MaterialDocument.Load(fileSystem, metal).Value("RoughnessFactor")).IsEqualTo(0.3);
        await Assert.That(fileSystem.ReadAllBytes(Glb)).IsEquivalentTo(reExport, CollectionOrdering.Matching);
    }

    /// <summary>Rewrites the material document with <paramref name="changes"/> over what it holds, adding any key it lacks.</summary>
    private static void EditMaterial(MemoryFileSystem fileSystem, UPath path, params (string Key, object Value)[] changes)
    {
        var edited = new CanonicalTomlTable();
        foreach (var (key, value) in MaterialDocument.Load(fileSystem, path))
        {
            edited.Add(key, changes.FirstOrDefault(change => change.Key == key) is { Key: not null } change ? change.Value : value);
        }

        foreach (var (key, value) in changes.Where(change => !edited.ContainsKey(change.Key))) edited.Add(key, value);
        fileSystem.WriteAllBytes(path, CanonicalTomlWriter.WriteBytes(edited));
    }

    [Test]
    public async Task a_re_exported_material_updates_the_document_and_keeps_its_paradise_only_fields()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var metal = MaterialDocument.Load(fileSystem, "/game/assets/models/crate.metal.material");
        var withKind = new CanonicalTomlTable();
        foreach (var (key, value) in metal) withKind.Add(key, value);
        withKind.Add("MaterialKind", "lava");
        fileSystem.WriteAllBytes("/game/assets/models/crate.metal.material", CanonicalTomlWriter.WriteBytes(withKind));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);   // settles the Paradise-only edit as no divergence

        // The artist re-exports with a different roughness on 'metal'.
        fileSystem.WriteAllBytes(Glb, CrateGlb(metalRoughness: 0.1));

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        var updated = MaterialDocument.Load(fileSystem, "/game/assets/models/crate.metal.material");
        await Assert.That(updated.Value("RoughnessFactor")).IsEqualTo(0.1);
        await Assert.That(updated.Value("MaterialKind")).IsEqualTo("lava");
    }

    [Test]
    public async Task a_ktx2_is_never_authored_so_extract_refuses_one_embedded()
    {
        var b = new GlbTestBuilder();
        byte[] ktx2 = [.. Ktx2Header.Identifier, 0, 0, 0, 0];
        var texture = b.AddTexture(source: b.AddImage(ktx2, "image/ktx2"));
        b.AddMaterial(new JsonObject { ["name"] = "wood", ["pbrMetallicRoughness"] = new JsonObject { ["baseColorTexture"] = new JsonObject { ["index"] = texture } } });
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        b.SetSceneRoots(b.AddNode(mesh: b.AddMesh(GlbTestBuilder.Primitive(position, material: 0)), name: "Crate"));
        using var embedded = Project(b.Build());

        var refused = AssetExtractor.Extract(embedded, s_layout, Glb);
        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Errors.Single()).Contains("KTX2");
        await Assert.That(embedded.FileExists("/game/assets/models/crate_0.ktx2")).IsFalse();
        await Assert.That(embedded.FileExists("/game/assets/models/crate.mesh")).IsFalse();
    }

    [Test]
    public async Task a_moved_extracted_file_is_followed_by_the_record_and_re_synced_in_place()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var meshGuid = SidecarMeta.Load(fileSystem, "/game/assets/models/crate.mesh.meta").Guid;

        var moved = AssetMover.Move(fileSystem, s_layout, "/game/assets/models/crate.mesh", "/game/assets/blobs/crate.mesh");
        await Assert.That(moved.Errors).IsEmpty();
        // mv rewrote the GLB's record on the spot, through its importer, like any reference; only the sidecar was written.
        await Assert.That(moved.Rewritten).Contains("models/crate.glb.meta");
        var recorded = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta"));
        await Assert.That(recorded.Mesh!.Path).IsEqualTo("blobs/crate.mesh");

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(result.Written).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.mesh")).IsFalse();
        await Assert.That(SidecarMeta.Load(fileSystem, "/game/assets/blobs/crate.mesh.meta").Guid).IsEqualTo(meshGuid);

        // And a removed one is a dangling reference the GLB reports, not a silent re-mint.
        var removed = AssetRemover.Remove(fileSystem, s_layout, "/game/assets/blobs/crate.mesh", force: true);
        await Assert.That(removed.Dangling.Any(d => d.ReferrerPath.GetName() == "crate.glb" && d.Where == "extract.mesh")).IsTrue();
    }

    [Test]
    public async Task duplicate_names_get_their_own_documents_and_slots_bind_by_index()
    {
        var b = new GlbTestBuilder();
        b.AddMaterial(new JsonObject { ["name"] = "Mat A", ["pbrMetallicRoughness"] = new JsonObject { ["metallicFactor"] = 0.0 } });
        b.AddMaterial(new JsonObject { ["name"] = "Mat/A", ["pbrMetallicRoughness"] = new JsonObject { ["metallicFactor"] = 1.0 } });
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, material: 1), GlbTestBuilder.Primitive(position, material: 0));
        b.SetSceneRoots(b.AddNode(mesh: mesh, name: "Crate"));
        using var fileSystem = Project(b.Build());

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.Mat_A.material")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.Mat_A_1.material")).IsTrue();
        await Assert.That(MaterialDocument.Load(fileSystem, "/game/assets/models/crate.Mat_A_1.material").Value("MetallicFactor")).IsEqualTo(1.0);

        var recorded = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta"));
        await Assert.That(recorded.Materials.Select(m => m.Index)).IsEquivalentTo([0, 1], CollectionOrdering.Matching);
        var root = PrefabDocumentSerializer.Load(fileSystem, "/game/assets/models/crate.prefab").Root;
        var slots = (IReadOnlyList<object>)root.Component(ModelExtraction.MaterialsComponentId)!.Data.Value("Slots")!;
        await Assert.That(((CanonicalInlineTable)slots[0]).Value("path")).IsEqualTo("models/crate.Mat_A_1.material");
        await Assert.That(((CanonicalInlineTable)slots[1]).Value("path")).IsEqualTo("models/crate.Mat_A.material");
    }

    /// <summary>One untextured triangle per material, each with its own metallic factor so a document's contents name the material it holds.</summary>
    private static byte[] MaterialsGlb(params (string Name, double Metallic)[] materials)
    {
        var b = new GlbTestBuilder();
        foreach (var (name, metallic) in materials)
        {
            b.AddMaterial(new JsonObject { ["name"] = name, ["pbrMetallicRoughness"] = new JsonObject { ["metallicFactor"] = metallic } });
        }

        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh([.. materials.Select((_, i) => GlbTestBuilder.Primitive(position, material: i))]);
        b.SetSceneRoots(b.AddNode(mesh: mesh, name: "Crate"));
        return b.Build();
    }

    private static Guid MaterialGuid(IFileSystem fileSystem, string name)
        => SidecarMeta.Load(fileSystem, $"/game/assets/models/crate.{name}.material.meta").Guid;

    private static double Metallic(IFileSystem fileSystem, string name)
        => (double)MaterialDocument.Load(fileSystem, $"/game/assets/models/crate.{name}.material").Value("MetallicFactor")!;

    [Test]
    public async Task a_material_inserted_mid_list_gets_its_own_document_and_moves_no_other()
    {
        // Issue #356: positional pairing rewrote every document after the insertion with its
        // neighbour's data, minted nothing for the new material and duplicated the last guid.
        using var fileSystem = Project(MaterialsGlb(("tunnel", 0.1), ("facade", 0.2), ("roof", 0.3)));
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        var guids = new[] { "tunnel", "facade", "roof" }.ToDictionary(name => name, name => MaterialGuid(fileSystem, name));

        fileSystem.WriteAllBytes(Glb, MaterialsGlb(("tunnel", 0.1), ("hidden", 0.9), ("facade", 0.2), ("roof", 0.3)));
        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(result.Written.Where(w => w.Path.EndsWith(".material")).Select(w => w.Path)).IsEquivalentTo(["models/crate.hidden.material"]);
        foreach (var (name, metallic) in new[] { ("tunnel", 0.1), ("facade", 0.2), ("roof", 0.3) })
        {
            await Assert.That(MaterialGuid(fileSystem, name)).IsEqualTo(guids[name]);
            await Assert.That(Metallic(fileSystem, name)).IsEqualTo(metallic);
        }

        await Assert.That(Metallic(fileSystem, "hidden")).IsEqualTo(0.9);
        var recorded = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Materials;
        await Assert.That(recorded.Select(m => m.Name)).IsEquivalentTo(["tunnel", "hidden", "facade", "roof"], CollectionOrdering.Matching);
        await Assert.That(recorded.Select(m => m.Index)).IsEquivalentTo([0, 1, 2, 3], CollectionOrdering.Matching);
        await Assert.That(recorded.Select(m => m.Entry.Reference.Guid).Distinct().Count()).IsEqualTo(4);
        await Assert.That(recorded.Single(m => m.Name == "facade").Entry.Reference.Guid).IsEqualTo(guids["facade"]);
    }

    [Test]
    public async Task a_removed_material_releases_its_document_without_shifting_the_rest()
    {
        using var fileSystem = Project(MaterialsGlb(("tunnel", 0.1), ("facade", 0.2), ("roof", 0.3)));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var roof = MaterialGuid(fileSystem, "roof");

        fileSystem.WriteAllBytes(Glb, MaterialsGlb(("tunnel", 0.1), ("roof", 0.3)));
        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(result.Written.Where(w => w.Path.EndsWith(".material"))).IsEmpty();
        await Assert.That(MaterialGuid(fileSystem, "roof")).IsEqualTo(roof);
        await Assert.That(Metallic(fileSystem, "roof")).IsEqualTo(0.3);
        await Assert.That(Metallic(fileSystem, "facade")).IsEqualTo(0.2);
        var recorded = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Materials;
        await Assert.That(recorded.Single(m => m.Index == 1).Entry.Reference.Guid).IsEqualTo(roof);
    }

    [Test]
    public async Task a_material_renamed_in_the_source_keeps_its_document_by_fingerprint()
    {
        using var fileSystem = Project(MaterialsGlb(("tunnel", 0.1), ("facade", 0.2)));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var facade = MaterialGuid(fileSystem, "facade");

        // Renamed and moved to the front: neither its name nor its index pairs it.
        fileSystem.WriteAllBytes(Glb, MaterialsGlb(("wall", 0.2), ("tunnel", 0.1)));
        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.wall.material")).IsFalse();
        var recorded = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Materials;
        await Assert.That(recorded.Single(m => m.Index == 0).Entry.Reference.Guid).IsEqualTo(facade);
        await Assert.That(recorded.Single(m => m.Index == 0).Name).IsEqualTo("wall");
    }

    private static ModelExtraction.NamedEntry RecordedMaterial(IFileSystem fileSystem, int materialIndex)
        => GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Materials.Single(m => m.Index == materialIndex);

    [Test]
    public async Task a_new_material_sharing_a_name_takes_none_of_the_existing_documents()
    {
        // The model has two "facade"s now; the name says nothing about which is which, so the
        // existing document stays with the material whose content it holds.
        using var fileSystem = Project(MaterialsGlb(("tunnel", 0.1), ("facade", 0.2)));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var facade = MaterialGuid(fileSystem, "facade");

        fileSystem.WriteAllBytes(Glb, MaterialsGlb(("facade", 0.9), ("tunnel", 0.1), ("facade", 0.2)));
        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(MaterialGuid(fileSystem, "facade")).IsEqualTo(facade);
        await Assert.That(Metallic(fileSystem, "facade")).IsEqualTo(0.2);
        await Assert.That(RecordedMaterial(fileSystem, 2).Entry.Reference.Guid).IsEqualTo(facade);
        var added = RecordedMaterial(fileSystem, 0).Entry.Reference;
        await Assert.That(added.Guid).IsNotEqualTo(facade);
        await Assert.That((double)MaterialDocument.Load(fileSystem, "/game/assets/" + added.Path).Value("MetallicFactor")!).IsEqualTo(0.9);
    }

    [Test]
    public async Task removing_one_of_two_same_named_materials_keeps_the_survivors_document()
    {
        using var fileSystem = Project(MaterialsGlb(("metal", 0.5), ("metal", 0.7)));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var survivor = MaterialGuid(fileSystem, "metal_1");

        // The survivor's name is unique now, but the record held it twice: its content decides.
        fileSystem.WriteAllBytes(Glb, MaterialsGlb(("metal", 0.7)));
        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(RecordedMaterial(fileSystem, 0).Entry.Reference.Guid).IsEqualTo(survivor);
        await Assert.That(Metallic(fileSystem, "metal_1")).IsEqualTo(0.7);
        await Assert.That(Metallic(fileSystem, "metal")).IsEqualTo(0.5);
    }

    [Test]
    public async Task a_new_material_reusing_a_renamed_materials_old_name_takes_a_fresh_document()
    {
        using var fileSystem = Project(MaterialsGlb(("A", 0.1), ("B", 0.2)));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var original = MaterialGuid(fileSystem, "A");

        // A is renamed X and keeps crate.A.material; then a new A arrives ahead of it.
        fileSystem.WriteAllBytes(Glb, MaterialsGlb(("X", 0.1), ("B", 0.2)));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        fileSystem.WriteAllBytes(Glb, MaterialsGlb(("A", 0.3), ("X", 0.1), ("B", 0.2)));
        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(result.Warnings.Any(w => w.Contains("document of its own"))).IsFalse();
        await Assert.That(RecordedMaterial(fileSystem, 1).Entry.Reference.Guid).IsEqualTo(original);
        await Assert.That(Metallic(fileSystem, "A")).IsEqualTo(0.1);
        var added = RecordedMaterial(fileSystem, 0).Entry.Reference;
        await Assert.That(added.Guid).IsNotEqualTo(original);
        await Assert.That((double)MaterialDocument.Load(fileSystem, "/game/assets/" + added.Path).Value("MetallicFactor")!).IsEqualTo(0.3);
    }

    [Test]
    public async Task a_record_naming_one_document_for_two_materials_is_split_rather_than_duplicated()
    {
        // Records already scrambled by positional pairing can name one document twice. The
        // second material gets a document of its own rather than a duplicate guid.
        using var fileSystem = Project(MaterialsGlb(("tunnel", 0.1), ("facade", 0.2)));
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        var meta = SidecarMeta.Load(fileSystem, Glb + ".meta");
        var extraction = GlbImportSettings.ReadExtraction(meta);
        var tunnel = extraction.Materials[0].Entry;
        GlbImportSettings.WriteExtraction(meta, extraction with
        {
            Materials = [extraction.Materials[0], extraction.Materials[1] with { Name = "stale", Entry = tunnel }],
        });
        meta.Save(fileSystem, Glb + ".meta");

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(result.Warnings.Any(w => w.Contains("crate.tunnel.material") && w.Contains("document of its own"))).IsTrue();
        await Assert.That(Metallic(fileSystem, "tunnel")).IsEqualTo(0.1);
        var recorded = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta")).Materials;
        await Assert.That(recorded.Select(m => m.Entry.Reference.Guid).Distinct().Count()).IsEqualTo(2);
        await Assert.That(recorded.Single(m => m.Index == 1).Entry.Reference.Path).IsEqualTo("models/crate.facade.material");
    }

    [Test]
    public async Task a_refused_entry_does_not_turn_the_ones_that_resolved_into_conflicts_on_retry()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);

        // The author edits 'metal'; the artist re-exports both the texture and 'metal'.
        var metal = MaterialDocument.Load(fileSystem, "/game/assets/models/crate.metal.material");
        var doc = new CanonicalTomlTable();
        foreach (var (key, value) in metal) doc.Add(key, key == "RoughnessFactor" ? 0.9 : value);
        if (!doc.ContainsKey("RoughnessFactor")) doc.Add("RoughnessFactor", 0.9);
        fileSystem.WriteAllBytes("/game/assets/models/crate.metal.material", CanonicalTomlWriter.WriteBytes(doc));
        byte[] repainted = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9, 9, 9];
        fileSystem.WriteAllBytes(Glb, CrateGlb(png: repainted, metalRoughness: 0.1));

        var refused = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Errors.Single()).Contains("crate.metal.material");
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(repainted, CollectionOrdering.Matching);

        // The retry sees the same one conflict, not a manufactured one on the image it already rewrote.
        var retry = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(retry.Errors.Single()).Contains("crate.metal.material");
        await Assert.That(retry.Written).IsEmpty();

        var resolved = AssetExtractor.Extract(fileSystem, s_layout, Glb, resolution: ConflictResolution.TakeDocument);
        await Assert.That(resolved.Succeeded).IsTrue();
    }

    [Test]
    public async Task the_project_default_directory_and_the_sidecar_override_place_the_output()
    {
        using var fileSystem = Project(manifest: "name = \"x\"\nschema_version = 1\n\n[extract]\ndirectory = \"extracted\"\n");

        var byProject = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(byProject.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/extracted/crate.mesh")).IsTrue();

        using var overridden = Project();
        var meta = SidecarMeta.Load(overridden, Glb + ".meta");
        meta.SetSetting(ExtractionRecord.Domain, new CanonicalTomlTable { { ExtractionRecord.ByKey, "glb" }, { ExtractionRecord.DirectoryKey, "models/crate" } });
        meta.Save(overridden, Glb + ".meta");

        var bySidecar = AssetExtractor.Extract(overridden, s_layout, Glb);
        await Assert.That(bySidecar.Errors).IsEmpty();
        await Assert.That(overridden.FileExists("/game/assets/models/crate/crate.mesh")).IsTrue();
    }

    [Test]
    public async Task the_per_kind_directories_place_each_kind_and_directory_is_their_fallback()
    {
        // `meshes` names nothing on purpose: the geometry documents take the section's fallback,
        // so a project can route the authored kinds away without also moving the cooked ones.
        using var fileSystem = Project(manifest: """
            name = "x"
            schema_version = 1

            [extract]
            directory = "cooked"
            skeletons = "animations"
            animations = "animations"
            materials = "materials"
            textures = "textures"
            prefabs = "prefabs/models"
            """);

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        foreach (var expected in new[]
                 {
                     "cooked/crate.mesh",
                     "animations/crate.skeleton",
                     "animations/crate.Bob.anim",
                     "materials/crate.wood.material",
                     "materials/crate.metal.material",
                     "textures/crate_0.png",
                     "prefabs/models/crate.prefab",
                 })
        {
            await Assert.That(fileSystem.FileExists($"/game/assets/{expected}")).IsTrue();
        }

        // Nothing lands beside the GLB any more, and the sidecar records where each kind went.
        await Assert.That(fileSystem.EnumerateFiles("/game/assets/models").Select(p => p.GetName()).Order(StringComparer.Ordinal))
            .IsEquivalentTo(new[] { "crate.glb", "crate.glb.meta" }, CollectionOrdering.Matching);

        var extraction = GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, Glb + ".meta"));
        await Assert.That(extraction.Mesh!.Path).IsEqualTo("cooked/crate.mesh");
        await Assert.That(extraction.Skeleton!.Path).IsEqualTo("animations/crate.skeleton");
        await Assert.That(extraction.Clips.Single().Reference.Path).IsEqualTo("animations/crate.Bob.anim");
        await Assert.That(extraction.Images.Single().Entry.Reference.Path).IsEqualTo("textures/crate_0.png");
        await Assert.That(extraction.Materials.Select(m => m.Entry.Reference.Path))
            .IsEquivalentTo(new[] { "materials/crate.wood.material", "materials/crate.metal.material" }, CollectionOrdering.Matching);

        await Assert.That(ProjectVerifier.Verify(fileSystem, s_layout).Where(f => f.Severity == VerifySeverity.Error)).IsEmpty();
    }

    [Test]
    public async Task a_sidecar_extract_directory_outranks_every_per_kind_key()
    {
        // A per-GLB directive is the more specific of the two, so it names ONE folder for
        // everything that GLB extracts to rather than merging with the project's routing.
        using var fileSystem = Project(manifest: """
            name = "x"
            schema_version = 1

            [extract]
            materials = "materials"
            prefabs = "prefabs"
            """);
        var meta = SidecarMeta.Load(fileSystem, Glb + ".meta");
        meta.SetSetting(ExtractionRecord.Domain, new CanonicalTomlTable { { ExtractionRecord.ByKey, "glb" }, { ExtractionRecord.DirectoryKey, "one-off" } });
        meta.Save(fileSystem, Glb + ".meta");

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/one-off/crate.wood.material")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/assets/one-off/crate.prefab")).IsTrue();
        await Assert.That(fileSystem.DirectoryExists("/game/assets/materials")).IsFalse();
        await Assert.That(fileSystem.DirectoryExists("/game/assets/prefabs")).IsFalse();
    }

    [Test]
    public async Task routing_a_kind_elsewhere_after_a_first_extract_leaves_the_files_it_already_placed()
    {
        // The recorded guid is the identity, so a second run re-syncs what it already wrote where
        // it now lives; only what the GLB has NO record of is placed by the new setting.
        using var fileSystem = Project();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();

        fileSystem.WriteAllText("/game/assets/project.toml", """
            name = "x"
            schema_version = 1

            [extract]
            materials = "materials"
            """);

        var again = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(again.Errors).IsEmpty();
        await Assert.That(again.Written).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.wood.material")).IsTrue();
        await Assert.That(fileSystem.DirectoryExists("/game/assets/materials")).IsFalse();
    }

    [Test]
    public async Task a_sidecar_from_before_the_record_moved_keeps_its_directory_and_its_identities()
    {
        // The record used to live in [glb], in glTF's shape. A tree minted then must not lose its
        // per-GLB `extract` directory or its recorded guids on the first run after the move: Target
        // would fall back to the default path, write new files there under NEW identities, and
        // orphan everything the project already references.
        using var fileSystem = Project();
        var meta = SidecarMeta.Load(fileSystem, Glb + ".meta");
        meta.SetSetting(ExtractionRecord.Domain, new CanonicalTomlTable { { ExtractionRecord.ByKey, "glb" }, { ExtractionRecord.DirectoryKey, "custom" } });
        meta.Save(fileSystem, Glb + ".meta");
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/custom/crate.wood.material")).IsTrue();

        var before = ExtractionRecord.Read(SidecarMeta.Load(fileSystem, Glb + ".meta"));

        // Rewrite that record the old way and take the new domain away entirely.
        var legacy = SidecarMeta.Load(fileSystem, Glb + ".meta");
        var glb = new CanonicalTomlTable { { "extract", "custom" } };
        if (before.OfKind(ExtractKind.Meshes).FirstOrDefault() is { } mesh) glb.Add("mesh", AssetReferenceCodec.Write(mesh.Reference));
        static object Named(ExtractedPart part) => new CanonicalInlineTable
        {
            { "index", (long)part.Index },
            { "name", part.Name },
            { "guid", DocumentGuid.Format(part.Reference.Guid) },
            { "path", part.Reference.Path },
            { "glb", part.SourceFingerprint! },
            { "doc", part.DocumentFingerprint! },
        };

        glb.Add("materials", before.OfKind(ExtractKind.Materials).Select(Named).ToList());

        // Preserve extracted image identities and locations even though the source still embeds
        // the bytes; deriving fresh files would lose the links to authored or moved textures.
        glb.Add("images", before.OfKind(ExtractKind.Textures).Select(Named).ToList());
        legacy.SetSetting(GlbImportSettings.Domain, glb);
        legacy.RemoveSetting(ExtractionRecord.Domain);
        legacy.Save(fileSystem, Glb + ".meta");

        var migrated = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(migrated.Errors).IsEmpty();
        await Assert.That(migrated.Written).IsEmpty();          // nothing re-written at a default path
        var after = ExtractionRecord.Read(SidecarMeta.Load(fileSystem, Glb + ".meta"));
        await Assert.That(after.Directory).IsEqualTo("custom");  // the per-GLB override survived
        var beforeSet = string.Join("\n", before.Parts.OrderBy(x => x.Reference.Path, StringComparer.Ordinal).Select(x => $"{x.Kind}/{x.Index} {x.Reference.Path} {x.Reference.Guid}"));
        var afterSet = string.Join("\n", after.Parts.OrderBy(x => x.Reference.Path, StringComparer.Ordinal).Select(x => $"{x.Kind}/{x.Index} {x.Reference.Path} {x.Reference.Guid}"));
        await Assert.That(afterSet).IsEqualTo(beforeSet);

        // And the legacy keys are gone, so this runs once.
        await Assert.That(SidecarMeta.Load(fileSystem, Glb + ".meta").Setting(GlbImportSettings.Domain)?.Value("mesh")).IsNull();
    }

    [Test]
    public async Task a_prefab_routed_where_the_scan_cannot_see_it_is_an_error_like_any_other_kind()
    {
        // The prefab is never recorded, so nothing downstream notices it landed somewhere the scan
        // ignores: it would have no identity, nothing could reference it, and the run would report
        // success. It is the one kind whose route the record cannot check, so the run checks it.
        using var fileSystem = Project(manifest: """
            name = "x"
            schema_version = 1

            [assets]
            ignore = ["hidden/*"]

            [extract]
            prefabs = "hidden"
            """);

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Any(e => e.Contains("extract.prefabs") && e.Contains("hidden/crate.prefab"))).IsTrue();

        // And again on a SECOND run, where Seed declines because the file is already there. Keying
        // the check on "this run wrote it" let an unindexed prefab from an earlier run pass.
        var second = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(second.Succeeded).IsFalse();
        await Assert.That(second.Errors.Any(e => e.Contains("extract.prefabs") && e.Contains("hidden/crate.prefab"))).IsTrue();

        // Routed somewhere the scan DOES see, the same project is clean.
        using var visible = Project(manifest: """
            name = "x"
            schema_version = 1

            [extract]
            prefabs = "prefabs"
            """);
        var fine = AssetExtractor.Extract(visible, s_layout, Glb);
        await Assert.That(fine.Errors).IsEmpty();
        await Assert.That(visible.FileExists("/game/assets/prefabs/crate.prefab")).IsTrue();
    }

    [Test]
    public async Task a_prefab_placed_elsewhere_is_not_reported_as_a_missing_route()
    {
        // Seed declines for two reasons, and only one of them is a problem. Here a prefab somewhere
        // else already places the mesh, so nothing is written at the extract path and there is
        // nothing to be unindexed — the run must stay clean.
        using var fileSystem = Project();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();

        // Move the generated prefab out of the way, into a folder the scan DOES see, and re-run:
        // the reference graph finds it placing the mesh, so Seed writes nothing at the old path.
        fileSystem.CreateDirectory("/game/assets/levels");
        foreach (var suffix in new[] { "", ".meta" })
        {
            fileSystem.MoveFile($"/game/assets/models/crate.prefab{suffix}", $"/game/assets/levels/placed.prefab{suffix}");
        }

        var again = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(again.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.prefab")).IsFalse();
        await Assert.That(again.Kept.Any(kept => kept.Contains("placed.prefab"))).IsTrue();
    }

    [Test]
    public async Task a_skinned_glbs_unindexed_skeleton_is_an_error_not_a_throw()
    {
        // The rigid path was covered; this is the skinned one, where the .skinnedmesh NAMES the
        // skeleton. Writing that document with an unresolved reference threw out of the codec
        // before anything could report it — and the watcher drains with no try/catch, so it
        // reached a save as a stack trace naming neither the GLB nor the directory.
        using var fileSystem = Project(SkinnedCrateGlb(), manifest: """
            name = "x"
            schema_version = 1

            [assets]
            ignore = ["hidden/*"]

            [extract]
            skeletons = "hidden"
            """);

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Any(e => e.Contains("extract.skeleton") && e.Contains("hidden/crate.skeleton"))).IsTrue();
        await Assert.That(result.Errors.All(e => !e.Contains("Parameter"))).IsTrue();

        // The mesh document is not written either: one that names a skeleton nothing carries would
        // be a dangling reference the build follows.
        await Assert.That(fileSystem.FileExists("/game/assets/models/crate.skinnedmesh")).IsFalse();
    }

    [Test]
    public async Task take_document_settles_an_image_conflict_instead_of_raising_it_forever()
    {
        using var fileSystem = Project();
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Errors).IsEmpty();

        // Both sides move: the GLB is re-exported with new pixels AND the extracted file is edited.
        fileSystem.WriteAllBytes(Glb, CrateGlb(png: [.. s_png, 9, 9]));
        fileSystem.WriteAllBytes("/game/assets/models/crate_0.png", [0xAB, 0xCD]);
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, Glb).Succeeded).IsFalse();

        var resolved = AssetExtractor.Extract(fileSystem, s_layout, Glb, resolution: ConflictResolution.TakeDocument);
        await Assert.That(resolved.Succeeded).IsTrue();
        await Assert.That(fileSystem.ReadAllBytes("/game/assets/models/crate_0.png")).IsEquivalentTo(new byte[] { 0xAB, 0xCD }, CollectionOrdering.Matching);

        // The point: the conflict is OVER. The GLB is never written, so the two sides stay
        // different — recording the old pair would raise the same conflict every run and leave
        // --take-document unable to settle anything.
        var again = AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(again.Succeeded).IsTrue();
        await Assert.That(again.Errors).IsEmpty();
    }

    [Test]
    public async Task an_extract_directory_the_scan_does_not_carry_is_an_error_naming_it()
    {
        // The sidecar records an output by guid, and the index is what hands one out. When it
        // cannot — here because the project ignores the folder the materials were routed into —
        // recording the entry threw out of the reference codec with a stack trace instead of
        // naming the directory at fault, which on a case-insensitive filesystem is what a
        // `models`/`Models` mismatch in `[extract]` looks like.
        using var fileSystem = Project(manifest: """
            name = "x"
            schema_version = 1

            [assets]
            ignore = ["hidden/*"]

            [extract]
            materials = "hidden"
            """);

        var result = AssetExtractor.Extract(fileSystem, s_layout, Glb);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Any(e => e.Contains("extract.materials[0]") && e.Contains("hidden/crate.wood.material"))).IsTrue();
        await Assert.That(result.Errors.All(e => !e.Contains("Parameter"))).IsTrue();
    }

    [Test]
    public async Task a_deleted_extracted_file_is_a_verify_error_against_the_glb()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);
        await Assert.That(ProjectVerifier.Verify(fileSystem, s_layout).Where(f => f.Severity == VerifySeverity.Error)).IsEmpty();

        // Deleted outside the tooling (a file manager, git): the GLB still says it was extracted.
        fileSystem.DeleteFile("/game/assets/models/crate.mesh");
        fileSystem.DeleteFile("/game/assets/models/crate.mesh.meta");

        var findings = ProjectVerifier.Verify(fileSystem, s_layout);

        var dangling = findings.Where(f => f.Severity == VerifySeverity.Error && f.Path == Glb).ToList();
        await Assert.That(dangling.Count).IsEqualTo(1);
        await Assert.That(dangling[0].Message).Contains("extract.mesh");
    }

    [Test]
    public async Task an_unextracted_glb_is_a_verify_warning_naming_the_verb()
    {
        using var fileSystem = Project();

        var findings = ProjectVerifier.Verify(fileSystem, s_layout);

        await Assert.That(findings.Count).IsEqualTo(1);
        await Assert.That(findings[0].Severity).IsEqualTo(VerifySeverity.Warning);
        await Assert.That(findings[0].Message).Contains("paradise assets extract");
    }

    [Test]
    public async Task the_extracted_tree_builds_without_opening_the_glb()
    {
        using var fileSystem = Project();
        AssetExtractor.Extract(fileSystem, s_layout, Glb);

        var result = new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder()).Run();

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.mesh")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.Bob.anim")).IsTrue();
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.wood.material")).IsTrue();
        await Assert.That(fileSystem.ReadAllText("/game/build/models/crate.wood.material")).Contains("BaseColorTexture = \"models/crate_0.ktx2\"");
        await Assert.That(fileSystem.FileExists("/game/build/models/crate.glb")).IsFalse();
    }
}
