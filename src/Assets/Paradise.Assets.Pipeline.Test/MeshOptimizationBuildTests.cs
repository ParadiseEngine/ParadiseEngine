using Microsoft.Extensions.Logging.Abstractions;

using Paradise.Assets.Documents;
using Paradise.Assets.Mesh;
using Paradise.Assets.Project;
using Paradise.Authoring;

using TUnit.Assertions.Enums;

namespace Paradise.Assets.Pipeline.Test;

/// <summary><c>[mesh] optimize</c> through a whole build: what it changes, what it leaves, and what makes it run again.</summary>
public class MeshOptimizationBuildTests
{
    private static readonly AssetProjectLayout s_layout = new("/game");

    private static readonly string[] s_outputs = ["props.mesh", "hero.skinnedmesh", "hero.skeleton", "hero.Sway.anim"];

    /// <summary>A rigid and a skinned model with a document for each part, none with settings.</summary>
    private static MemoryFileSystem Project()
    {
        var fileSystem = ProjectVerifierTests.CreateProject();
        AssetReference Write(string name, byte[] bytes)
        {
            fileSystem.WriteAllBytes($"/game/assets/models/{name}", bytes);
            return new AssetReference(ProjectVerifierTests.Mint(fileSystem, $"/game/assets/models/{name}"), $"models/{name}");
        }

        var props = Write("props.glb", OptimizableMeshes.RigidGlb());
        var hero = Write("hero.glb", OptimizableMeshes.SkinnedGlb());
        Write("props.mesh", new MeshReferenceDocument(props, MeshSlot.Mesh).WriteBytes());
        var skeleton = Write("hero.skeleton", new MeshReferenceDocument(hero, MeshSlot.Skeleton).WriteBytes());
        Write("hero.skinnedmesh", new MeshReferenceDocument(hero, MeshSlot.SkinnedMesh, Skeleton: skeleton).WriteBytes());
        Write("hero.Sway.anim", new MeshReferenceDocument(hero, MeshSlot.Clip, "Sway", 0).WriteBytes());
        return fileSystem;
    }

    private static void Set(IFileSystem fileSystem, string document, CanonicalTomlTable? settings)
    {
        UPath path = $"/game/assets/models/{document}.meta";
        var meta = SidecarMeta.Load(fileSystem, path);
        if (settings is null) meta.RemoveSetting(MeshImportSettings.Domain);
        else meta.SetSetting(MeshImportSettings.Domain, settings);
        meta.Save(fileSystem, path);
    }

    private static CanonicalTomlTable Optimize => new() { { MeshImportSettings.OptimizeKey, true } };

    private static Dictionary<string, byte[]> Build(MemoryFileSystem fileSystem)
    {
        var result = new BuildRunner(fileSystem, s_layout, null).Run();
        if (!result.Succeeded) throw new InvalidOperationException(string.Join("\n", result.Errors));
        return Outputs(fileSystem);
    }

    private static Dictionary<string, byte[]> Outputs(IFileSystem fileSystem)
        => s_outputs.ToDictionary(name => name, name => fileSystem.ReadAllBytes($"/game/build/models/{name}"), StringComparer.Ordinal);

    private static Dictionary<string, string> Sources(IFileSystem fileSystem)
        => fileSystem.EnumerateFiles("/game/assets", "*", SearchOption.AllDirectories)
            .ToDictionary(path => path.FullName, path => Convert.ToHexString(fileSystem.ReadAllBytes(path)), StringComparer.Ordinal);

    /// <summary>What v0.80.0 (355e348) builds from the same project, so a document without settings is known to be untouched.</summary>
    [Test]
    public async Task documents_without_settings_cook_to_the_bytes_they_did_before_there_were_any()
    {
        using var fileSystem = Project();

        await Assert.That(new BuildRunner(fileSystem, s_layout, null).Run().Errors).IsEmpty();

        await Assert.That(Digest(fileSystem, "props.mesh")).IsEqualTo("0c07eecd49fde8217570282afe9a1e7b4cd8206768f6eb81e90a831b8f9d9d4c");
        await Assert.That(Digest(fileSystem, "hero.skinnedmesh")).IsEqualTo("610c6c133d71d44a85d3e6d13bb6939354d41f7accbf0669488f33b4ea68a647");
    }

    private static string Digest(IFileSystem fileSystem, string output)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(fileSystem.ReadAllBytes($"/game/build/models/{output}")));

    [Test]
    public async Task an_opted_in_mesh_is_optimized_and_every_other_output_and_every_source_is_untouched()
    {
        using var fileSystem = Project();
        var plain = Build(fileSystem);
        Set(fileSystem, "props.mesh", Optimize);
        Set(fileSystem, "hero.skinnedmesh", Optimize);
        var sources = Sources(fileSystem);

        var optimized = Build(fileSystem);

        await Assert.That(Sources(fileSystem)).IsEquivalentTo(sources);
        await Assert.That(optimized["hero.skeleton"]).IsEquivalentTo(plain["hero.skeleton"], CollectionOrdering.Matching);
        await Assert.That(optimized["hero.Sway.anim"]).IsEquivalentTo(plain["hero.Sway.anim"], CollectionOrdering.Matching);
        foreach (var name in new[] { "props.mesh", "hero.skinnedmesh" })
        {
            var before = MeshBlobFormat.Read(plain[name]);
            var after = MeshBlobFormat.Read(optimized[name]);
            await Assert.That(after.VertexCount).IsLessThan(before.VertexCount);
            await Assert.That(optimized[name].Length).IsLessThan(plain[name].Length);
            await Assert.That(after.Draws).IsEquivalentTo(before.Draws, CollectionOrdering.Matching);
            await Assert.That(after.Skin?.Skeleton).IsEqualTo(before.Skin?.Skeleton);
            await Assert.That(after.Skin?.Joints ?? []).IsEquivalentTo(before.Skin?.Joints ?? [], CollectionOrdering.Matching);
            for (var draw = 0; draw < before.Draws.Count; draw++)
            {
                await Assert.That(OptimizableMeshes.Triangles(after, draw).Order(StringComparer.Ordinal)
                    .SequenceEqual(OptimizableMeshes.Triangles(before, draw).Order(StringComparer.Ordinal))).IsTrue();
            }
        }
    }

    [Test]
    public async Task the_same_project_builds_the_same_bytes_again()
    {
        using var first = Project();
        using var second = Project();
        foreach (var fileSystem in new[] { first, second })
        {
            Set(fileSystem, "props.mesh", Optimize);
            Set(fileSystem, "hero.skinnedmesh", Optimize);
        }

        var one = Build(first);
        var two = Build(second);

        foreach (var name in s_outputs) await Assert.That(two[name]).IsEquivalentTo(one[name], CollectionOrdering.Matching);
    }

    [Test]
    public async Task an_unchanged_build_reuses_the_mesh_and_a_changed_setting_rebuilds_only_it()
    {
        using var fileSystem = Project();
        Set(fileSystem, "props.mesh", Optimize);
        Set(fileSystem, "hero.skinnedmesh", Optimize);
        var first = Build(fileSystem);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var name in s_outputs) fileSystem.SetLastWriteTime($"/game/build/models/{name}", stamp);

        Build(fileSystem);
        foreach (var name in s_outputs) await Assert.That(Rebuilt(fileSystem, name, stamp)).IsFalse();

        Set(fileSystem, "props.mesh", new CanonicalTomlTable { { MeshImportSettings.OptimizeKey, true }, { MeshImportSettings.VertexCacheKey, false } });
        var ordered = Build(fileSystem);
        foreach (var name in s_outputs) await Assert.That(Rebuilt(fileSystem, name, stamp)).IsEqualTo(name == "props.mesh");
        await Assert.That(ordered["props.mesh"].SequenceEqual(first["props.mesh"])).IsFalse();
    }

    [Test]
    public async Task taking_the_setting_out_gives_the_plain_mesh_back()
    {
        using var fileSystem = Project();
        var plain = Build(fileSystem);
        Set(fileSystem, "props.mesh", Optimize);
        await Assert.That(Build(fileSystem)["props.mesh"].SequenceEqual(plain["props.mesh"])).IsFalse();

        Set(fileSystem, "props.mesh", null);

        await Assert.That(Build(fileSystem)["props.mesh"]).IsEquivalentTo(plain["props.mesh"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task another_optimizer_rebuilds_what_the_last_one_built()
    {
        using var fileSystem = Project();
        Set(fileSystem, "props.mesh", Optimize);
        IReadOnlyList<IAssetImporter> Chain(string optimizer) =>
        [
            .. AssetImporters.All.Where(importer => importer is not (MeshImporter or SkinnedMeshImporter)),
            new MeshImporter { OptimizerIdentity = optimizer },
            new SkinnedMeshImporter(),
        ];
        bool Built(string optimizer, DateTime stamp)
        {
            fileSystem.SetLastWriteTime("/game/build/models/props.mesh", stamp);
            var result = new BuildRunner(fileSystem, s_layout, null, importers: Chain(optimizer)).Run();
            if (!result.Succeeded) throw new InvalidOperationException(string.Join("\n", result.Errors));
            return Rebuilt(fileSystem, "props.mesh", stamp);
        }

        new BuildRunner(fileSystem, s_layout, null, importers: Chain("one")).Run();
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await Assert.That(Built("one", stamp)).IsFalse();
        await Assert.That(Built("two", stamp)).IsTrue();
        await Assert.That(new MeshImporter().OptimizerIdentity).IsEqualTo(MeshOptimizer.Identity);
        await Assert.That(new SkinnedMeshImporter().OptimizerIdentity).IsEqualTo(MeshOptimizer.Identity);
        await Assert.That(MeshOptimizer.Identity).StartsWith("meshoptimizer=1.3 ");
    }

    [Test]
    public async Task a_bad_setting_is_an_error_of_verify_and_of_the_build()
    {
        using var fileSystem = Project();
        Set(fileSystem, "props.mesh", new CanonicalTomlTable { { "optimise", true } });

        var finding = ProjectVerifier.Verify(fileSystem, s_layout).Single(found => found.Severity == VerifySeverity.Error);
        var result = new BuildRunner(fileSystem, s_layout, null).Run();

        await Assert.That(finding.Path.GetName()).IsEqualTo("props.mesh.meta");
        await Assert.That(finding.Message).Contains("'optimise'");
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Single()).Contains("'optimise'");
    }

    [Test]
    public async Task verify_warns_of_the_setting_beside_the_model_where_nothing_reads_it()
    {
        using var fileSystem = Project();
        Set(fileSystem, "props.glb", Optimize);
        Set(fileSystem, "props.mesh", Optimize);

        var finding = ProjectVerifier.Verify(fileSystem, s_layout).Single(found => found.Message.Contains("[mesh]", StringComparison.Ordinal));

        await Assert.That(finding.Severity).IsEqualTo(VerifySeverity.Warning);
        await Assert.That(finding.Path.GetName()).IsEqualTo("props.glb.meta");
        await Assert.That(finding.Message).Contains(".mesh or .skinnedmesh document");
    }

    [Test]
    public async Task the_setting_survives_a_re_extraction_of_the_model()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        fileSystem.WriteAllBytes("/game/assets/models/props.glb", OptimizableMeshes.RigidGlb());
        ProjectVerifierTests.Mint(fileSystem, "/game/assets/models/props.glb");
        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, "/game/assets/models/props.glb").Errors).IsEmpty();
        Set(fileSystem, "props.mesh", Optimize);

        await Assert.That(AssetExtractor.Extract(fileSystem, s_layout, "/game/assets/models/props.glb").Errors).IsEmpty();

        var kept = SidecarMeta.Load(fileSystem, "/game/assets/models/props.mesh.meta").Setting(MeshImportSettings.Domain);
        await Assert.That(MeshImportSettings.Instance.Optimization(kept)).IsNotNull();
    }

    [Test]
    public async Task a_geometry_bake_reads_the_order_the_model_has()
    {
        using var fileSystem = Project();
        var guid = SidecarMeta.Load(fileSystem, "/game/assets/models/props.mesh.meta").Guid;
        MeshData Bake() => new CookedMeshes(fileSystem, AssetIndex.Scan(fileSystem, s_layout.Assets), NullLogger.Instance).Read(new AssetReference(guid, "models/props.mesh"), [])!;
        var plain = Bake();

        Set(fileSystem, "props.mesh", Optimize);

        await Assert.That(Bake().Indices).IsEquivalentTo(plain.Indices, CollectionOrdering.Matching);
    }

    private static bool Rebuilt(IFileSystem fileSystem, string output, DateTime stamp)
        => fileSystem.GetLastWriteTime($"/game/build/models/{output}").ToUniversalTime() != stamp;
}
