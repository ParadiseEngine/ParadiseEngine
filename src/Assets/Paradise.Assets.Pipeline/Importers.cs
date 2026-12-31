using Microsoft.Extensions.Logging;

using Paradise.Animation;
using Paradise.Animation.Offline;
using Paradise.Assets.Documents;
using Paradise.Assets.Mesh;
using Paradise.Assets.Gltf;
using Paradise.Assets.Project;
using Paradise.Authoring;
using Paradise.Export.Serialization;

using Zio;

namespace Paradise.Assets.Pipeline;

/// <summary>PNG/JPEG → KTX2 through the content-addressed cache.</summary>
public sealed class TextureImporter : IAssetImporter
{
    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".png", ".jpg", ".jpeg");

    /// <inheritdoc />
    public IReadOnlyList<IImportSettingsDomain> SettingsDomains => [TextureImportSettings.Instance];

    /// <inheritdoc />
    public string Name => "texture";

    /// <inheritdoc />
    public bool RecordsIdentity => true;

    /// <summary>Each encode runs <c>ktx</c> in its own temporary directory and the artifact cache is safe
    /// for concurrent stores, so textures, the slowest part of a cold build, encode in parallel.</summary>
    public bool SupportsConcurrentImport => true;

    /// <summary>A texture ships as the KTX2 encoded from it, never as the PNG.</summary>
    public string? BuiltPath(ImportContext context, ReferenceResolution asset, out string? problem)
    {
        problem = null;
        return Path.ChangeExtension(asset.Path, ".ktx2");
    }

    /// <inheritdoc />
    public bool Import(ImportContext context, List<string> errors)
    {
        if (!context.HasExtension(".png", ".jpg", ".jpeg")) return false;

        var settings = context.Meta!.Setting(TextureImportSettings.Domain);
        if (settings is not null && TextureImportSettings.Instance.Problem(settings) is { } problem)
        {
            errors.Add($"{context.Source}: sidecar {problem}");
            return true;
        }

        var preset = TextureImportSettings.Instance.PresetOf(settings) ?? DefaultPresetFor(context);
        var bytes = context.FileSystem.ReadAllBytes(context.Asset);
        UPath destination = "/" + Path.ChangeExtension(context.Source, ".ktx2");

        if (TextureStep.Encode(context, bytes, context.Asset.GetExtensionWithDot()!, preset, destination, errors))
        {
            ImporterLog.Encoded(context.Log, context.Source);
        }

        return true;
    }

    // Said out loud: a wrong guess is a colour-space bug with no other symptom, and the sidecar
    // is where to pin the answer.
    private static TexturePreset DefaultPresetFor(ImportContext context)
    {
        if (context.MaterialPreset() is { } bound)
        {
            ImporterLog.PresetFromMaterial(context.Log, context.Source, bound);
            return bound;
        }

        var preset = KtxTextureEncoder.FromKtxPreset(
            TextureEncodePolicy.PresetFromImageName(Path.GetFileNameWithoutExtension(context.Asset.GetName())));
        ImporterLog.PresetInferred(context.Log, context.Source, preset);
        return preset;
    }
}

/// <summary>Claims model sources for extraction and reference tracking without producing a built source-container file.</summary>
/// <remarks>Extraction creates reference documents, materials, textures and a prefab seed; their importers produce runtime outputs.</remarks>
public sealed class GlbImporter : IAssetImporter
{
    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => ModelSource.IsModel(candidate.Asset);

    /// <inheritdoc />
    public IReadOnlyList<IImportSettingsDomain> SettingsDomains => [GlbImportSettings.Instance];

    /// <summary>What a GLB yields. A <c>.skeleton</c> falls back to the geometry's directory because that is where it has always landed; a project files it with the rig's clips by saying so.</summary>
    public static IReadOnlyList<ExtractKindDeclaration> DeclaredKinds { get; } =
    [
        new(ExtractKind.Meshes),
        new(ExtractKind.Skeletons, FallsBackTo: ExtractKind.Meshes),
        new(ExtractKind.Animations),
        new(ExtractKind.Materials),
        new(ExtractKind.Textures),
        new(ExtractKind.Prefabs),
    ];

    /// <inheritdoc />
    public IReadOnlyList<ExtractKindDeclaration> ExtractKinds => DeclaredKinds;

    /// <inheritdoc />
    /// <remarks>Geometry, or a rig or clip alone (an animation-only source extracts its skeleton and clips), in any of its models. A source that cannot be converted says yes: extracting it is what names the failure to the author.</remarks>
    public bool HasParts(IFileSystem fileSystem, UPath source)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (!fileSystem.FileExists(source)) return false;
        try
        {
            return Models(fileSystem, source).Any(asset => MeshContainer.HasParts(ModelSource.ReadGlb(fileSystem, source, asset: asset)));
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    /// <inheritdoc />
    public bool HasAuthoredParts(IFileSystem fileSystem, UPath source)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (!fileSystem.FileExists(source)) return false;
        try
        {
            return Models(fileSystem, source).Any(asset => AssetExtractor.HasAuthoredParts(ModelSource.ReadGlb(fileSystem, source, asset: asset)));
        }
        catch (InvalidDataException)
        {
            return false;   // the build's or extract's error to name
        }
    }

    /// <summary>Each model of the source by its asset GUID: one null for a source that is one model.</summary>
    private static IReadOnlyList<Guid?> Models(IFileSystem fileSystem, UPath source)
        => ModelSource.Assets(fileSystem, source) is { Count: > 0 } assets ? [.. assets.Select(asset => (Guid?)asset.Guid)] : [null];

    /// <inheritdoc />
    /// <remarks>A sidecar that will not parse is the sidecar's own finding, not this one's: true keeps the caller quiet about a file already reported.</remarks>
    public bool IsExtracted(IFileSystem fileSystem, UPath source)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        var sidecar = SidecarMeta.PathFor(source);
        if (!fileSystem.FileExists(sidecar)) return false;
        try
        {
            return ExtractionRecord.Read(SidecarMeta.Load(fileSystem, sidecar)).Authored;
        }
        catch (SidecarMetaException)
        {
            return true;
        }
    }

    /// <inheritdoc />
    public ExtractResult Extract(ExtractRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return AssetExtractor.Extract(
            request.FileSystem, request.Layout, request.Source, request.Importers,
            request.Resolution, request.Logger, request.GeneratePrefab, request.Maintainer, request.Index, request.References);
    }

    /// <inheritdoc />
    public ExtractResult MintReferences(ExtractRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return AssetExtractor.MintReferences(
            request.FileSystem, request.Layout, request.Source, request.Importers, request.Logger, request.Maintainer, request.Index, request.References);
    }

    /// <inheritdoc />
    public AssetReferences References(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!ModelSource.IsModel(asset) || context.Classify(asset) != AssetClass.Foreign) return AssetReferences.None;

        var relative = context.Relative(asset);
        var recorded = GlbImportSettings.BySlot(MeshReferences.Recorded(context.FileSystem, asset));
        var sites = new List<ReferenceSite>();
        foreach (var named in MeshContainer.Read(context.FileSystem, asset))
        {
            if (recorded.TryGetValue(named.Slot, out var entry) && MeshContainer.SameUri(entry.Uri, named.Uri))
            {
                // The container is never rewritten, so its uri keeps naming where the file was
                // when it was exported; the path the sidecar records is what catches up.
                sites.Add(new ReferenceSite(named.Slot, entry.Reference, entry.Reference.Path, entry.Reference.Path));
            }
            else
            {
                // A changed uri is a re-export: the recorded identity no longer describes what
                // the container spells, so the site is path-only until it is re-resolved.
                var note = recorded.ContainsKey(named.Slot) ? "changed its uri since its identity was recorded (a re-export)" : null;
                sites.Add(new ReferenceSite(named.Slot, null, MeshContainer.AssetPathFor(relative, named.Uri), named.Uri, note));
            }
        }

        // What extract made of it is the GLB's too: a moved blob is followed, a removed one is
        // a dangling reference the author hears about, not a file that quietly re-mints.
        foreach (var extraction in Extractions(context, asset))
        {
            foreach (var (where, reference) in extraction.Entries())
            {
                sites.Add(new ReferenceSite(where, reference, reference.Path, reference.Path));
            }
        }

        return new AssetReferences(sites);
    }

    /// <inheritdoc />
    public RepairedDocument? Rewrite(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        var repaired = MeshReferences.Apply(context.FileSystem, asset, MeshReferences.Reconcile(context.FileSystem, context.Index, asset));

        var extractions = Extractions(context, asset);
        var changes = new List<string>();
        var repointed = extractions.Select(extraction => extraction.Repointed(reference => Current(context.Index, reference), changes)).ToList();
        if (changes.Count == 0) return repaired;

        var sidecar = SidecarMeta.PathFor(asset);
        var meta = SidecarMeta.Load(context.FileSystem, sidecar);
        GlbImportSettings.WriteExtractions(meta, repointed[0].Directory, repointed);
        meta.Save(context.FileSystem, sidecar);
        return new RepairedDocument(sidecar, [.. repaired?.Repointed ?? [], .. changes]);
    }

    /// <summary>What the sidecar records as extracted, one record per model; none with no sidecar, or one verify already reports as unreadable.</summary>
    private static IReadOnlyList<ModelExtraction> Extractions(ReferenceContext context, UPath asset)
    {
        var sidecar = SidecarMeta.PathFor(asset);
        if (!context.FileSystem.FileExists(sidecar)) return [];
        try
        {
            return GlbImportSettings.ReadExtractions(SidecarMeta.Load(context.FileSystem, sidecar));
        }
        catch (SidecarMetaException)
        {
            return [];
        }
    }

    /// <summary>Where the asset the reference names is now, or null to leave a reference that resolves to nothing as the evidence it is.</summary>
    private static AssetReference? Current(AssetIndex index, AssetReference reference)
    {
        var resolution = index.Resolve(reference);
        return resolution.Status is ReferenceStatus.Resolved or ReferenceStatus.Stale ? resolution.Current : null;
    }

    /// <inheritdoc />
    public string Name => "glb";

    /// <inheritdoc />
    public bool RecordsIdentity => true;

    /// <summary>
    /// A model source ships nothing, so nothing can be built FOR a reference to it: a document that
    /// wants the mesh references the <c>.mesh</c> document the watcher minted, the way it references
    /// a <c>.skeleton</c> or an <c>.anim</c>, and that document's importer answers. The message
    /// names the document to point at when the sidecar knows it.
    /// </summary>
    public string? BuiltPath(ImportContext context, ReferenceResolution asset, out string? problem)
    {
        var sidecar = SidecarMeta.PathFor(asset.Asset);
        IReadOnlyList<AssetReference> documents = [];
        try
        {
            if (context.FileSystem.FileExists(sidecar))
            {
                documents = [.. GlbImportSettings.ReadExtractions(SidecarMeta.Load(context.FileSystem, sidecar)).Select(extraction => extraction.Mesh).OfType<AssetReference>()];
            }
        }
        catch (SidecarMetaException)
        {
            // The reference is wrong either way; verify reports the sidecar on its own.
        }

        problem = documents switch
        {
            [] => $"references model '{asset.Path}', which ships nothing and has no mesh document yet; run `paradise assets watch` (or `paradise assets extract {asset.Path}`) to mint one, then reference that",
            [var mesh] => $"references model '{asset.Path}', which ships nothing; reference its mesh document '{mesh.Path}' (guid {DocumentGuid.Format(mesh.Guid)}) instead",
            _ => $"references model '{asset.Path}', which ships nothing; reference one of its mesh documents instead: {string.Join(", ", documents.Select(mesh => $"'{mesh.Path}'"))}",
        };
        return null;
    }

    /// <summary>
    /// Ships NOTHING: a model source is interchange, and what the runtime draws is what <c>extract</c>
    /// made of it (<c>.mesh</c>, <c>.skeleton</c>, <c>.anim</c>, <c>.material</c>, the textures),
    /// each through its own importer. A model nobody extracted is <c>verify</c>'s warning, not a
    /// build error: the build is correct, there is just nothing of it to build.
    /// </summary>
    public bool Import(ImportContext context, List<string> errors) => ModelSource.IsModel(context.Asset);
}

/// <summary>Encodes or fetches a texture import's KTX2 output through the artifact cache.</summary>
internal static class TextureStep
{
    private const string CacheKind = "ktx2";

    public static string NoEncoder(ImportContext context) =>
        $"{context.Source}: no ktx CLI available to encode textures — run tools/ktx/KtxBootstrap, " +
        $"install KTX-Software, or set {KtxTool.PathEnvironmentVariable}";

    /// <summary>True when <paramref name="destination"/> now holds the KTX2; false with the error reported.</summary>
    public static bool Encode(ImportContext context, byte[] source, string sourceExtension, TexturePreset preset, UPath destination, List<string> errors)
    {
        if (context.Encoder is null)
        {
            errors.Add(NoEncoder(context));
            return false;
        }

        var quality = context.Profile.TextureQuality;
        var key = context.Encoder.CacheKey(source, sourceExtension, preset, quality);
        if (context.Cache.TryFetch(CacheKind, key, context.Output, destination, context.Encoder.Problem)) return true;

        if (!context.Encoder.TryEncode(source, sourceExtension, preset, quality, out var ktx2, out var error))
        {
            errors.Add($"{context.Source}: texture encode failed: {error}");
            return false;
        }

        context.Output.WriteAllBytes(destination, ktx2);
        context.Cache.Store(CacheKind, key, context.Output, destination);
        return true;
    }
}

/// <summary>Committed audio banks: verified elsewhere, copied through byte-identical.</summary>
public sealed class AudioImporter : IAssetImporter
{
    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".bnk", ".wem");

    /// <inheritdoc />
    public string Name => "audio";

    /// <inheritdoc />
    public bool RecordsIdentity => true;

    /// <inheritdoc />
    public bool SupportsConcurrentImport => true;

    /// <inheritdoc />
    public bool Import(ImportContext context, List<string> errors)
    {
        if (!context.HasExtension(".bnk", ".wem")) return false;

        context.Output.WriteAllBytes("/" + context.Source, context.FileSystem.ReadAllBytes(context.Asset));
        return true;
    }
}

/// <summary>Compiles one authoring document into the export contract; every document is baked, so a prop can be played on its own.</summary>
public sealed class PrefabImporter : IAssetImporter
{
    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => candidate.HasExtension(AssetClassifier.PrefabSuffix);

    /// <inheritdoc />
    public AssetReferences References(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Classify(asset) != AssetClass.Prefab) return AssetReferences.None;

        PrefabDocument document;
        try
        {
            document = PrefabDocumentSerializer.Load(context.FileSystem, asset);
        }
        catch (PrefabDocumentException error)
        {
            return AssetReferences.Unreadable(error.Message);
        }

        var sites = DocumentReferences.Enumerate(document)
            .Select(found => new ReferenceSite(found.Where, found.Reference, found.Reference.Path, found.Reference.Path))
            .ToList();
        return new AssetReferences(sites);
    }

    /// <inheritdoc />
    public RepairedDocument? Rewrite(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        // A document's paths ARE its bytes; a build-time reconcile leaves them for --fix.
        return context.RewriteSources ? ReferenceRepair.FixDocument(context.FileSystem, context.Index, asset) : null;
    }

    /// <inheritdoc />
    public string Name => "prefab";

    /// <inheritdoc />
    public bool RecordsIdentity => true;

    public string? BuiltPath(ImportContext context, ReferenceResolution asset, out string? problem)
    {
        problem = null;
        return Path.ChangeExtension(asset.Path, DocumentOutput.PrefabExtension(context.Profile, context.Target));
    }

    /// <inheritdoc />
    public bool Import(ImportContext context, List<string> errors)
    {
        if (!context.HasExtension(AssetClassifier.PrefabSuffix)) return false;
        if (DocumentOutput.Unsupported(context, errors)) return true;

        PrefabDocument document;
        try
        {
            document = PrefabDocumentSerializer.Load(context.FileSystem, context.Asset);
        }
        catch (PrefabDocumentException error)
        {
            errors.Add(error.Message);
            return true;
        }

        var failures = new List<string>();
        var prefabExtension = DocumentOutput.PrefabExtension(context.Profile, context.Target);
        var configExtension = DocumentOutput.Extension(context.Profile);
        var level = PrefabBake.Bake(
            document, Referenced, prefabExtension, configExtension, failures,
            reference =>
            {
                var built = context.RequireRuntimeAsset(reference, out var problem);
                // Thrown, not returned: the bake reports it against the object and component that
                // carry the reference, and never sees the authored path stand in for a built one.
                return built ?? throw new FormatException(problem);
            }, context.RequireRuntimeAsset);
        if (failures.Count > 0)
        {
            foreach (var failure in failures) errors.Add($"{context.Source}: {failure}");
            return true;
        }

        var text = DocumentOutput.PrefabAsJson(context.Profile, context.Target)
            ? ExportJsonWriter.SerializeToString(level)
            : ExportTomlWriter.SerializeToString(level);

        context.Output.WriteAllBytes(
            "/" + Path.ChangeExtension(context.Source, prefabExtension),
            DocumentOutput.Utf8NoBom.GetBytes(text));
        return true;

        PrefabDocument? Referenced(Paradise.Authoring.AssetReference reference)
        {
            try
            {
                // By guid: a prefab renamed outside `mv` still carries this instance's identity,
                // and the path half of the reference is only a hint. An unfound reference has no
                // file to open; verify already reported it, and the resolver reports the instance.
                var resolution = context.Resolve(reference);
                return resolution.Found ? PrefabDocumentSerializer.Load(context.FileSystem, resolution.Asset) : null;
            }
            catch (PrefabDocumentException)
            {
                return null;   // reported against the referenced document, which is also built
            }
        }
    }
}

/// <summary>
/// The cook behind mesh, skinned-mesh, skeleton and clip documents: each names a model source and
/// slot, read through the context so source edits and moves become recorded dependencies.
/// The slot's cooked output is written at the
/// document's own path. A build cooks each model once for the run of documents naming it (see
/// <see cref="CookedModelCache"/>), and the build index skips the whole step when neither side
/// changed. <see cref="CookedMeshes"/> reads meshes through the same <see cref="Read"/>,
/// <see cref="Model(IFileSystem, AssetIndex, string, MeshReferenceDocument, ReferenceResolution, ILogger, List{string})"/>
/// and <see cref="Mesh"/>, so a bake sees the geometry this step writes.
/// </summary>
internal static class MeshReferenceStep
{
    public static bool Cook(ImportContext context, MeshSlot slot, List<string> errors)
    {
        if (Read(context.FileSystem, context.Asset, context.Source, slot, errors) is not { } document) return true;

        var resolution = context.Resolve(document.Source);
        if (Model(context, document, resolution, errors) is not { } cooked) return true;

        byte[] blob;
        switch (slot)
        {
            case MeshSlot.Mesh:
                if (Mesh(cooked, slot, context.Source, resolution.Path, errors) is not { } rigid) return true;
                if (Optimized(context, rigid, errors) is not { } rigidMesh) return true;

                blob = Paradise.Assets.Mesh.MeshBlobFormat.Write(rigidMesh);
                break;

            case MeshSlot.SkinnedMesh:
                if (Mesh(cooked, slot, context.Source, resolution.Path, errors) is not { } skinned) return true;
                if (!SharedSkeleton(context, document, errors, out var meshAvatar)) return true;

                if (meshAvatar is not null)
                {
                    var bindProblems = new List<string>();
                    if (SkeletonBinding.Mesh(skinned, cooked, meshAvatar.Archive, meshAvatar.Path, bindProblems) is not { } rebound)
                    {
                        foreach (var bindProblem in bindProblems) errors.Add($"{context.Source}: {resolution.Path}: {bindProblem}");
                        return true;
                    }

                    skinned = rebound;
                }

                // The blob names the skeleton by its BUILT path: the runtime opens the mesh, reads
                // where its skeleton is, and opens that, deriving nothing.
                var skeletonPath = context.RequireRuntimeAsset(document.Skeleton!, out var skeletonProblem);
                if (skeletonPath is null)
                {
                    errors.Add($"{context.Source}: as its skeleton, {skeletonProblem}");
                    return true;
                }

                if (Optimized(context, skinned, errors) is not { } skinnedMesh) return true;

                blob = Paradise.Assets.Mesh.MeshBlobFormat.Write(skinnedMesh with { Skin = skinned.Skin! with { Skeleton = skeletonPath } });
                break;

            case MeshSlot.Skeleton:
                if (cooked.Skeleton is null)
                {
                    errors.Add($"{context.Source}: {resolution.Path} has no node tree to cook a skeleton from");
                    return true;
                }

                blob = cooked.Skeleton;
                break;

            default:
                if (Clip(cooked, document, out var clipIndex, out var problem) is not { } clip)
                {
                    errors.Add($"{context.Source}: {resolution.Path} {problem}");
                    return true;
                }

                if (cooked.Skeleton is null)
                {
                    errors.Add($"{context.Source}: {resolution.Path} has no node tree to cook a clip over");
                    return true;
                }

                var settings = ClipSettings(context, resolution.Asset);
                if (RootMotionJoint(settings, cooked, document, clipIndex, resolution.Asset, out var rootProblem) is not { } rootMotionJoint)
                {
                    errors.Add($"{context.Source}: {resolution.Path} {rootProblem}");
                    return true;
                }

                if (!SharedSkeleton(context, document, errors, out var clipAvatar)) return true;

                var skeletonArchive = cooked.Skeleton;
                if (clipAvatar is not null)
                {
                    var bindProblems = new List<string>();
                    if (SkeletonBinding.Clip(clip, rootMotionJoint, cooked, clipAvatar.Archive, clipAvatar.Path, bindProblems, out var boundRootMotion, out var note) is not { } rebound)
                    {
                        foreach (var bindProblem in bindProblems) errors.Add($"{context.Source}: {resolution.Path}: {bindProblem}");
                        return true;
                    }

                    if (note is not null) ImporterLog.ClipBoundWithRestJoints(context.Log, context.Source, note);
                    clip = rebound;
                    rootMotionJoint = boundRootMotion;
                    skeletonArchive = clipAvatar.Archive;
                }

                try
                {
                    blob = GltfCook.BuildClip(clip, skeletonArchive, settings is null ? null : GlbImportSettings.ReadOptimization(settings), rootMotionJoint);
                }
                catch (ArgumentException failure)
                {
                    errors.Add($"{context.Source}: {resolution.Path} {failure.Message}");
                    return true;
                }

                break;
        }

        context.Output.WriteAllBytes("/" + context.Source, blob);
        return true;
    }

    /// <summary>What shapes a mesh besides its files: the converter and Blender (<see cref="ModelSource.ConversionSignature"/>), and the optimizer, whose libraries can change while the pipeline's code does not.</summary>
    internal static string MeshSignature(CacheSignatureContext context, Func<string?> blenderVersion, string optimizer)
        => $"{ModelSource.ConversionSignature(context, blenderVersion)};{optimizer}";

    /// <summary>The mesh with the steps its document's <c>[mesh]</c> settings ask for, itself when they ask for none, or null with the problem reported.</summary>
    /// <remarks>Never the cooked model's own mesh changed: the build keeps that for the other documents naming it.</remarks>
    private static MeshData? Optimized(ImportContext context, MeshData mesh, List<string> errors)
    {
        var settings = context.Meta?.Setting(MeshImportSettings.Domain);
        if (settings is not null && MeshImportSettings.Instance.Problem(settings) is { } problem)
        {
            errors.Add($"{context.Source}: sidecar {problem}");
            return null;
        }

        if (MeshImportSettings.Instance.Optimization(settings) is not { } steps) return mesh;
        if (MeshOptimizer.Problem is { } unavailable)
        {
            errors.Add($"{context.Source}: [{MeshImportSettings.Domain}] {MeshImportSettings.OptimizeKey}: {unavailable}");
            return null;
        }

        MeshData optimized;
        try
        {
            optimized = MeshOptimization.Apply(mesh, steps);
        }
        catch (InvalidDataException failure)
        {
            errors.Add($"{context.Source}: {failure.Message}");
            return null;
        }

        if (context.Log.IsEnabled(LogLevel.Information))
        {
            var (before, triangles) = MeshOptimization.VertexCache(mesh);
            var (after, _) = MeshOptimization.VertexCache(optimized);
            ImporterLog.MeshOptimized(context.Log, context.Source, mesh.VertexCount, optimized.VertexCount, triangles, before, after);
        }

        return optimized;
    }

    /// <summary>A skeleton cooked from another model than the part's, as the cook binds to it: its <c>ozz-skeleton</c> archive and its document's path.</summary>
    internal sealed record Avatar(byte[] Archive, string Path);

    /// <summary>
    /// The skeleton <paramref name="document"/> binds to when it is another model's, read and cooked
    /// through the context so its document and model are this part's inputs; null when the document
    /// names no skeleton or its own model's, which cooks as it always did.
    /// </summary>
    /// <returns>False with the problem reported when the reference resolves to nothing, to something other than a skeleton document, or to a skeleton that will not cook.</returns>
    private static bool SharedSkeleton(ImportContext context, MeshReferenceDocument document, List<string> errors, out Avatar? avatar)
    {
        avatar = null;
        if (document.Skeleton is not { } reference) return true;

        var resolution = context.Resolve(reference);
        if (!resolution.Found)
        {
            errors.Add($"{context.Source}: as its skeleton, references '{reference.Path}' (guid {DocumentGuid.Format(reference.Guid)}), which no asset under assets/ carries");
            return false;
        }

        if (SkeletonProblem(resolution.Asset, resolution.Path) is { } wrongKind)
        {
            errors.Add($"{context.Source}: {wrongKind}");
            return false;
        }

        var problems = new List<string>();
        if (Read(context.FileSystem, resolution.Asset, resolution.Path, MeshSlot.Skeleton, problems) is not { } skeleton)
        {
            foreach (var problem in problems) errors.Add($"{context.Source}: as its skeleton, {problem}");
            return false;
        }

        if (IsSameModel(document, skeleton)) return true;

        if (Model(context, skeleton, context.Resolve(skeleton.Source), errors) is not { } model) return false;
        if (model.Skeleton is null)
        {
            errors.Add($"{context.Source}: as its skeleton, {resolution.Path} names '{skeleton.Source.Path}', which has no node tree to cook a skeleton from");
            return false;
        }

        avatar = new Avatar(model.Skeleton, resolution.Path);
        return true;
    }

    /// <summary>Why <paramref name="asset"/> cannot be a part's skeleton, or null when it is a <c>.skeleton</c> document.</summary>
    internal static string? SkeletonProblem(UPath asset, string path)
        => MeshReferenceDocument.SlotOf(asset) == MeshSlot.Skeleton
            ? null
            : $"names '{path}' as its skeleton, which is not a {MeshReferenceDocument.SkeletonSuffix} document";

    /// <summary>Whether the skeleton is of the part's own model, the binding the per-model cook already has.</summary>
    internal static bool IsSameModel(MeshReferenceDocument part, MeshReferenceDocument skeleton)
        => part.Source.Guid == skeleton.Source.Guid && part.Asset?.Guid == skeleton.Asset?.Guid;

    /// <summary>The reference document at <paramref name="asset"/>, or null with the problem reported when it does not parse or names a slot other than the <paramref name="slot"/> its extension cooks.</summary>
    internal static MeshReferenceDocument? Read(IFileSystem fileSystem, UPath asset, string source, MeshSlot slot, List<string> errors)
    {
        MeshReferenceDocument document;
        try
        {
            document = MeshReferenceDocument.Parse(fileSystem.ReadAllText(asset), source);
        }
        catch (FormatException failure)
        {
            errors.Add(failure.Message);
            return null;
        }

        if (document.Slot != slot)
        {
            errors.Add($"{source}: names slot '{MeshReferenceDocument.Spell(document.Slot)}' but its extension cooks a '{MeshReferenceDocument.Spell(slot)}'; the extension is what the build writes");
            return null;
        }

        return document;
    }

    /// <summary><see cref="Model(IFileSystem, AssetIndex, string, MeshReferenceDocument, ReferenceResolution, ILogger, List{string})"/> through the build's <see cref="CookedModelCache"/>, recording the model's inputs against this document either way.</summary>
    private static CookedGlb? Model(ImportContext context, MeshReferenceDocument document, ReferenceResolution model, List<string> errors)
    {
        if (context.CookedModels is not { } models || context.FileSystem is not ObservedSources observed)
        {
            return Model(context.FileSystem, context.Sources, context.Source, document, model, context.Log, errors);
        }

        var asset = document.Asset?.Guid;
        if (model.Found && models.Find(model.Asset, asset, out var inputs) is { } kept)
        {
            observed.Replay(inputs);
            return kept;
        }

        // Read through an observer of its own, so what the model depends on can be replayed
        // into the documents that reuse it.
        using var reading = new ObservedSources(observed, context.Sources);
        var cooked = Model(reading, context.Sources, context.Source, document, model, context.Log, errors);
        observed.Replay(reading.Records);
        if (cooked is not null) models.Keep(model.Asset, asset, cooked, reading.Records);
        return cooked;
    }

    /// <summary>The model <paramref name="model"/> resolves to, cooked; null with the problem reported when it is missing, not a model, or will not cook.</summary>
    internal static CookedGlb? Model(IFileSystem fileSystem, AssetIndex index, string source, MeshReferenceDocument document, ReferenceResolution model, ILogger log, List<string> errors)
    {
        if (!model.Found)
        {
            errors.Add($"{source}: names model '{document.Source.Path}' (guid {DocumentGuid.Format(document.Source.Guid)}), which no asset under assets/ carries");
            return null;
        }

        if (!ModelSource.IsModel(model.Asset))
        {
            errors.Add($"{source}: names '{model.Path}' as its model, which is not one ({string.Join(", ", ModelSource.Extensions)})");
            return null;
        }

        try
        {
            return GltfCook.Cook(GltfSceneReader.ReadGeometry(ModelSource.ReadGlb(fileSystem, model.Asset, log, document.Asset?.Guid, index)));
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException)
        {
            errors.Add($"{source}: {model.Path}{(document.Asset is null ? "" : $" [{document.Asset.Name}]")}: {error.Message}");
            return null;
        }
    }

    /// <summary>The cooked mesh a <paramref name="slot"/> of <see cref="MeshSlot.Mesh"/> or <see cref="MeshSlot.SkinnedMesh"/> writes, or null with the problem reported when the model's skin says it is the other kind.</summary>
    internal static MeshData? Mesh(CookedGlb cooked, MeshSlot slot, string source, string modelPath, List<string> errors)
    {
        if (slot == MeshSlot.Mesh && cooked.Mesh.Layout == MeshVertexLayout.Skinned)
        {
            errors.Add($"{source}: {modelPath} has a skin, so it is a skinned mesh; its document is a {MeshReferenceDocument.SkinnedMeshSuffix} — run `paradise assets watch` (or `paradise assets extract {modelPath}`) to mint it, and reference that");
            return null;
        }

        if (slot == MeshSlot.SkinnedMesh && cooked.Mesh.Layout != MeshVertexLayout.Skinned)
        {
            errors.Add($"{source}: {modelPath} has no skin, so it is a rigid mesh; its document is a {MeshReferenceDocument.MeshSuffix} — run `paradise assets watch` (or `paradise assets extract {modelPath}`) to mint it, and reference that");
            return null;
        }

        return cooked.Mesh;
    }

    /// <summary>The model's sidecar, read through the observed filesystem for its clip decimation and per-clip settings, or null when it is absent or unreadable (reported as a warning).</summary>
    /// <remarks>Without it a clip cooks undecimated and without root motion; ordinary clip conversion and quantization still apply.</remarks>
    private static SidecarMeta? ClipSettings(ImportContext context, UPath glb)
    {
        var sidecar = SidecarMeta.PathFor(glb);
        if (!context.FileSystem.FileExists(sidecar)) return null;
        try
        {
            return SidecarMeta.Load(context.FileSystem, sidecar);
        }
        catch (SidecarMetaException failure)
        {
            ImporterLog.SidecarUnreadableForClip(context.Log, context.Source, sidecar.ToString(), failure.Message);
            return null;
        }
    }

    /// <summary>The joint clip <paramref name="clipIndex"/>'s root motion follows by the model's <c>[glb].clips</c> settings, <see cref="AnimationBlob.NoRootMotion"/> for a clip without it, or null with the problem when the setting names no joint the model has.</summary>
    internal static int? RootMotionJoint(SidecarMeta? settings, CookedGlb cooked, MeshReferenceDocument document, int clipIndex, UPath model, out string problem)
    {
        problem = "";
        if (settings is null
            || GlbImportSettings.ClipSetting(settings, document.Asset?.Guid, [.. cooked.Clips.Select(clip => clip.Name)], clipIndex) is not { RootMotion: true } setting)
        {
            return AnimationBlob.NoRootMotion;
        }

        var joint = GltfCook.RootMotionJoint(cooked, setting.RootBone, out var missing);
        if (joint != AnimationBlob.NoRootMotion) return joint;
        problem = $"{missing}, which clip '{cooked.Clips[clipIndex].Name}' needs for its root motion ([{GlbImportSettings.Domain}].{GlbImportSettings.ClipsKey} index {setting.Index} in {SidecarMeta.PathFor(model)})";
        return null;
    }

    /// <summary>The name decides when it names exactly one clip; the recorded hash finds a clip the DCC renamed; the index is the last tiebreak.</summary>
    internal static ClipData? Clip(CookedGlb cooked, MeshReferenceDocument document, out string problem) => Clip(cooked, document, out _, out problem);

    /// <inheritdoc cref="Clip(CookedGlb, MeshReferenceDocument, out string)"/>
    /// <param name="index">The found clip's glTF animation index, what its <c>[glb].clips</c> settings are keyed by.</param>
    internal static ClipData? Clip(CookedGlb cooked, MeshReferenceDocument document, out int index, out string problem)
    {
        problem = "";
        index = -1;
        var named = document.Name is null ? [] : Enumerable.Range(0, cooked.Clips.Count).Where(i => cooked.Clips[i].Name == document.Name).ToList();
        if (named.Count == 1) return cooked.Clips[index = named[0]];
        if (document.Hash is { } hash)
        {
            for (var i = 0; i < cooked.Clips.Count; i++)
            {
                if (GltfCook.ClipFingerprint(cooked.Clips[i]) == hash) return cooked.Clips[index = i];
            }
        }

        if (document.Index is { } recorded && recorded < cooked.Clips.Count) return cooked.Clips[index = recorded];

        var available = cooked.Clips.Count == 0 ? "no clips" : "clips " + string.Join(", ", cooked.Clips.Select(clip => $"'{clip.Name}'"));
        problem = named.Count > 1
            ? $"has {named.Count} clips named '{document.Name}' and no index picks one; re-run `paradise assets extract` on the GLB"
            : $"has no clip named '{document.Name ?? $"#{document.Index}"}' ({available}); re-run `paradise assets extract` on the GLB, or delete this document";
        return null;
    }

    public static AssetReferences References(ReferenceContext context, UPath asset)
    {
        if (context.Classify(asset) != AssetClass.MeshReference) return AssetReferences.None;

        MeshReferenceDocument document;
        try
        {
            document = MeshReferenceDocument.Load(context.FileSystem, asset);
        }
        catch (FormatException failure)
        {
            return AssetReferences.Unreadable(failure.Message);
        }

        var sites = new List<ReferenceSite> { new("source", document.Source, document.Source.Path, document.Source.Path) };
        if (document.Skeleton is { } skeleton) sites.Add(new ReferenceSite("skeleton", skeleton, skeleton.Path, skeleton.Path));
        return new AssetReferences(sites);
    }

    /// <summary>The asset <paramref name="named"/> stands for, under the name its collection has now; null when that is the name it has, or the source holds no such asset or cannot say.</summary>
    /// <remarks>The name is a hint repaired like a path half: the GUID is what resolves it.</remarks>
    internal static ModelAsset? CurrentAsset(IFileSystem fileSystem, UPath model, ModelAsset named)
    {
        if (!ModelSource.CanHoldAssets(model)) return null;
        try
        {
            return ModelSource.Assets(fileSystem, model).FirstOrDefault(asset => asset.Guid == named.Guid) is { } current && current.Name != named.Name ? current : null;
        }
        catch (InvalidDataException)
        {
            return null;   // the source's own problem, reported when it is built or extracted
        }
    }

    public static RepairedDocument? Rewrite(ReferenceContext context, UPath asset)
    {
        if (!context.RewriteSources) return null;

        MeshReferenceDocument document;
        try
        {
            document = MeshReferenceDocument.Load(context.FileSystem, asset);
        }
        catch (FormatException)
        {
            return null;   // verify's finding
        }

        var repointed = new List<string>();
        var repaired = document;
        var source = context.Index.Resolve(document.Source);
        if (source.Status == ReferenceStatus.Stale)
        {
            repaired = repaired with { Source = source.Current };
            repointed.Add($"{document.Source.Path} -> {source.Path}");
        }

        if (document.Skeleton is { } skeleton && context.Index.Resolve(skeleton) is { Status: ReferenceStatus.Stale } bound)
        {
            repaired = repaired with { Skeleton = bound.Current };
            repointed.Add($"{skeleton.Path} -> {bound.Path}");
        }

        if (document.Asset is { } named && source.Found && CurrentAsset(context.FileSystem, source.Asset, named) is { } current)
        {
            repaired = repaired with { Asset = current };
            repointed.Add($"asset '{named.Name}' -> '{current.Name}'");
        }

        if (repointed.Count == 0) return null;
        context.FileSystem.WriteAllBytes(asset, repaired.WriteBytes());
        return new RepairedDocument(asset, repointed);
    }
}

/// <summary>The <c>*.mesh</c> step: a rigid mesh reference cooked to the mesh blob (<see cref="Paradise.Assets.Mesh.MeshBlobFormat"/>) of the GLB it names. A GLB with a skin is a <see cref="SkinnedMeshImporter"/>'s, and a <c>.mesh</c> over one is an error saying so.</summary>
public sealed class MeshImporter : IAssetImporter
{
    public string Name => "mesh";

    public bool RecordsIdentity => true;

    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => candidate.HasExtension(MeshReferenceDocument.MeshSuffix);

    /// <inheritdoc />
    public bool Import(ImportContext context, List<string> errors)
        => context.HasExtension(MeshReferenceDocument.MeshSuffix) && MeshReferenceStep.Cook(context, MeshSlot.Mesh, errors);

    /// <inheritdoc />
    public IReadOnlyList<IImportSettingsDomain> SettingsDomains => [MeshImportSettings.Instance];

    /// <inheritdoc cref="MeshReferenceStep.MeshSignature" />
    public string CacheSignatureFor(CacheSignatureContext context) => MeshReferenceStep.MeshSignature(context, BlenderVersion, OptimizerIdentity);

    /// <inheritdoc cref="MeshOptimizer.Identity" />
    internal string OptimizerIdentity { get; init; } = MeshOptimizer.Identity;

    /// <inheritdoc cref="BlenderModelConverter.InstalledVersion" />
    internal Func<string?> BlenderVersion { get; init; } = BlenderModelConverter.InstalledVersion;

    /// <inheritdoc />
    public AssetReferences References(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        return MeshReferenceStep.References(context, asset);
    }

    /// <inheritdoc />
    public RepairedDocument? Rewrite(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        return MeshReferenceStep.Rewrite(context, asset);
    }
}

/// <summary>
/// The <c>*.skinnedmesh</c> step: a skinned mesh reference cooked to the mesh blob of the GLB it
/// names, with the built path of the skeleton the document binds it to written into the blob's
/// skin. Its own kind rather than a flag on <see cref="MeshImporter"/>, so a game's authoring can
/// accept a <c>.skinnedmesh</c> where a rig is required and nothing else.
/// </summary>
public sealed class SkinnedMeshImporter : IAssetImporter
{
    public string Name => "skinnedmesh";

    public bool RecordsIdentity => true;

    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => candidate.HasExtension(MeshReferenceDocument.SkinnedMeshSuffix);

    /// <inheritdoc />
    public bool Import(ImportContext context, List<string> errors)
        => context.HasExtension(MeshReferenceDocument.SkinnedMeshSuffix) && MeshReferenceStep.Cook(context, MeshSlot.SkinnedMesh, errors);

    /// <inheritdoc />
    public IReadOnlyList<IImportSettingsDomain> SettingsDomains => [MeshImportSettings.Instance];

    /// <inheritdoc cref="MeshReferenceStep.MeshSignature" />
    public string CacheSignatureFor(CacheSignatureContext context) => MeshReferenceStep.MeshSignature(context, BlenderVersion, OptimizerIdentity);

    /// <inheritdoc cref="MeshOptimizer.Identity" />
    internal string OptimizerIdentity { get; init; } = MeshOptimizer.Identity;

    /// <inheritdoc cref="BlenderModelConverter.InstalledVersion" />
    internal Func<string?> BlenderVersion { get; init; } = BlenderModelConverter.InstalledVersion;

    /// <inheritdoc />
    public AssetReferences References(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        return MeshReferenceStep.References(context, asset);
    }

    /// <inheritdoc />
    public RepairedDocument? Rewrite(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        return MeshReferenceStep.Rewrite(context, asset);
    }
}

/// <summary>The <c>*.skeleton</c> and <c>*.anim</c> step: references cooked to ozz archives (<see cref="Paradise.Animation.OzzArchive"/>) of the GLB they name.</summary>
public sealed class AnimationImporter : IAssetImporter
{
    public string Name => "animation";

    public bool RecordsIdentity => true;

    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => candidate.HasExtension(MeshReferenceDocument.SkeletonSuffix, MeshReferenceDocument.ClipSuffix);

    /// <inheritdoc />
    public bool Import(ImportContext context, List<string> errors)
    {
        if (context.HasExtension(MeshReferenceDocument.SkeletonSuffix)) return MeshReferenceStep.Cook(context, MeshSlot.Skeleton, errors);
        if (context.HasExtension(MeshReferenceDocument.ClipSuffix)) return MeshReferenceStep.Cook(context, MeshSlot.Clip, errors);
        return false;
    }

    /// <inheritdoc cref="ModelSource.ConversionSignature" />
    public string CacheSignatureFor(CacheSignatureContext context) => ModelSource.ConversionSignature(context, BlenderVersion);

    /// <inheritdoc cref="BlenderModelConverter.InstalledVersion" />
    internal Func<string?> BlenderVersion { get; init; } = BlenderModelConverter.InstalledVersion;

    /// <inheritdoc />
    public AssetReferences References(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        return MeshReferenceStep.References(context, asset);
    }

    /// <inheritdoc />
    public RepairedDocument? Rewrite(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        return MeshReferenceStep.Rewrite(context, asset);
    }
}

/// <summary>
/// The <c>*.material</c> step: a config that references textures. Bakes each texture slot to the
/// KTX2 the texture step writes for it — by the reference's guid, through <see cref="ImportContext.Resolve"/>,
/// so a moved texture is a recorded input — and declares those references so the graph, <c>mv</c>,
/// <c>rm</c> and <c>verify</c> follow them. The pairs of extension textures the renderer binds as one are
/// packed into companions of the built material (<see cref="TexturePacking"/>).
/// </summary>
public sealed class MaterialImporter : IAssetImporter
{
    public string Name => "material";

    public bool RecordsIdentity => true;

    public string? BuiltPath(ImportContext context, ReferenceResolution asset, out string? problem)
    {
        problem = null;
        return Path.ChangeExtension(asset.Path, DocumentOutput.MaterialExtension(context.Profile));
    }

    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => candidate.HasExtension(MaterialDocument.Suffix);

    /// <inheritdoc />
    public bool Import(ImportContext context, List<string> errors)
    {
        if (!context.HasExtension(MaterialDocument.Suffix)) return false;
        if (DocumentOutput.Unsupported(context, errors)) return true;

        CanonicalTomlTable material;
        try
        {
            material = MaterialDocument.Parse(context.FileSystem.ReadAllText(context.Asset), context.Source);
        }
        catch (FormatException failure)
        {
            errors.Add(failure.Message);
            return true;
        }

        var before = errors.Count;
        var packed = new Dictionary<string, string>(StringComparer.Ordinal);
        var baked = MaterialDocument.Bake(TexturePacking.Apply(context, material, packed, errors), reference =>
        {
            var built = context.RequireRuntimeAsset(reference, out var problem);
            if (problem is not null) errors.Add($"{context.Source}: {problem}");
            return built;
        });
        if (errors.Count > before) return true;
        foreach (var (key, built) in packed) baked.Add(key, built);

        var extension = DocumentOutput.MaterialExtension(context.Profile);
        var text = context.Profile.DocumentFormat == DocumentFormat.Json
            ? CanonicalJson.ToNode(baked).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })
            : CanonicalTomlWriter.WriteString(baked);
        context.Output.WriteAllBytes(
            "/" + Path.ChangeExtension(context.Source, extension),
            DocumentOutput.Utf8NoBom.GetBytes(text));
        return true;
    }

    /// <inheritdoc />
    public AssetReferences References(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Classify(asset) != AssetClass.Material) return AssetReferences.None;

        CanonicalTomlTable material;
        try
        {
            material = MaterialDocument.Load(context.FileSystem, asset);
        }
        catch (FormatException failure)
        {
            return AssetReferences.Unreadable(failure.Message);
        }

        var sites = MaterialDocument.References(material)
            .Select(found => new ReferenceSite(found.Key, found.Reference, found.Reference.Path, found.Reference.Path))
            .ToList();
        return new AssetReferences(sites);
    }

    /// <inheritdoc />
    public RepairedDocument? Rewrite(ReferenceContext context, UPath asset)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.RewriteSources) return null;

        CanonicalTomlTable material;
        try
        {
            material = MaterialDocument.Load(context.FileSystem, asset);
        }
        catch (FormatException)
        {
            return null;   // verify's finding
        }

        var repointed = new List<string>();
        var updated = MaterialDocument.Rewrite(material, reference =>
        {
            var resolution = context.Index.Resolve(reference);
            if (resolution.Status != ReferenceStatus.Stale) return reference;
            repointed.Add($"{reference.Path} -> {resolution.Path}");
            return resolution.Current;
        });
        if (updated is null) return null;

        context.FileSystem.WriteAllBytes(asset, CanonicalTomlWriter.WriteBytes(updated));
        return new RepairedDocument(asset, repointed);
    }
}

/// <summary>Authored config documents, compiled to the profile's document format.</summary>
public sealed class ConfigImporter : IAssetImporter
{
    /// <inheritdoc />
    public bool Claims(ImportCandidate candidate) => candidate.HasExtension(".toml") && !candidate.IsManifest;

    /// <inheritdoc />
    public string Name => "config";

    /// <summary>A config is addressed by path, not identity — its manifest entry carries no guid.</summary>
    public bool RecordsIdentity => false;

    public string? BuiltPath(ImportContext context, ReferenceResolution asset, out string? problem)
    {
        problem = null;
        return Path.ChangeExtension(asset.Path, DocumentOutput.Extension(context.Profile));
    }

    /// <inheritdoc />
    public bool Import(ImportContext context, List<string> errors)
    {
        // Compiling the manifest would ship the source project's profiles as game data.
        if (!context.HasExtension(".toml") || context.IsManifest) return false;
        if (DocumentOutput.Unsupported(context, errors)) return true;

        if (!ConfigDocument.TryCanonicalize(context.FileSystem.ReadAllText(context.Asset), out var canonical, out var error))
        {
            errors.Add($"{context.Source}: {error}");
            return true;
        }

        // Canonicalized even for JSON output, so a document refused as source is refused here too.
        var text = canonical;
        if (context.Profile.DocumentFormat == DocumentFormat.Json)
        {
            try
            {
                text = ConfigDocument.ToJson(canonical, context.Source);
            }
            catch (FormatException failure)
            {
                // inf/nan are legal TOML and have no JSON spelling; the error names source and key.
                errors.Add(failure.Message);
                return true;
            }
        }

        context.Output.WriteAllBytes(
            "/" + Path.ChangeExtension(context.Source, DocumentOutput.Extension(context.Profile)),
            DocumentOutput.Utf8NoBom.GetBytes(text));
        return true;
    }
}

internal static class DocumentOutput
{
    public static readonly System.Text.UTF8Encoding Utf8NoBom = new(false);

    public static string Extension(BuildProfile profile)
        => profile.DocumentFormat == DocumentFormat.Json ? ".json" : ".toml";

    /// <summary>Play keeps <c>.prefab</c> (TOML inside) so spawners and the editor's Play button still name a file that exists; the runtime dispatches on extension.</summary>
    public static string PrefabExtension(BuildProfile profile, ProjectOutputTarget target)
        => target == ProjectOutputTarget.Play ? AssetClassifier.PrefabSuffix : Extension(profile);

    /// <summary>
    /// A material keeps its <c>.material</c> name in the build tree; what changes with the profile is
    /// the text inside (TOML or JSON), which a reader tells apart by its first character. Keeping the
    /// suffix is what lets a built prefab's slot list say what KIND of document it names, the same
    /// way <c>.mesh</c> and <c>.anim</c> do, instead of the format the build happened to choose.
    /// </summary>
    public static string MaterialExtension(BuildProfile profile) => MaterialDocument.Suffix;

    public static bool PrefabAsJson(BuildProfile profile, ProjectOutputTarget target)
        => target != ProjectOutputTarget.Play && profile.DocumentFormat == DocumentFormat.Json;

    /// <summary><see langword="true"/> when the importer must stop.</summary>
    public static bool Unsupported(ImportContext context, List<string> errors)
    {
        if (context.Profile.DocumentFormat is DocumentFormat.Toml or DocumentFormat.Json) return false;

        errors.Add($"{context.Source}: document_format \"{context.Profile.DocumentFormat}\" output is not implemented yet (toml and json are)");
        return true;
    }
}

/// <summary>The importers' log messages, in one place because they are spread over several importer classes.</summary>
/// <remarks><c>[LoggerMessage]</c> needs a partial class to generate into, and an importer is not
/// one. The <see cref="ILogger"/> parameters are NOT nullable, and cannot be: the generator emits
/// an unguarded <c>logger.IsEnabled(...)</c>, so a nullable parameter fails the build with CS8602
/// inside generated code. A build with nothing listening carries <c>NullLogger.Instance</c>
/// instead, which is why <see cref="ImportContext.Log"/> is non-nullable too.</remarks>
internal static partial class ImporterLog
{
    [LoggerMessage(EventId = 30, Level = LogLevel.Information, Message = "ktx2: {Source}")]
    public static partial void Encoded(ILogger logger, string source);

    [LoggerMessage(EventId = 31, Level = LogLevel.Information, Message = "texture: {Source} has no preset in its sidecar; {Preset} inferred from the name")]
    public static partial void PresetInferred(ILogger logger, string source, TexturePreset preset);

    [LoggerMessage(EventId = 32, Level = LogLevel.Warning, Message = "clip: {Source} cooked with every key and no root motion because its GLB's sidecar {Sidecar} does not parse ({Problem}); `paradise assets verify` names the fault")]
    public static partial void SidecarUnreadableForClip(ILogger logger, string source, string sidecar, string problem);

    [LoggerMessage(EventId = 32, Level = LogLevel.Information, Message = "{Source}: {Note}")]
    public static partial void PresetNote(ILogger logger, string source, string note);

    [LoggerMessage(EventId = 33, Level = LogLevel.Warning, Message = "clip: {Source} is bound to a shared skeleton by joint name — {Note}")]
    public static partial void ClipBoundWithRestJoints(ILogger logger, string source, string note);

    [LoggerMessage(EventId = 35, Level = LogLevel.Information, Message = "mesh: {Source} optimized: vertices {VerticesBefore} -> {VerticesAfter}, and a 16-entry vertex cache misses {MissesBefore} -> {MissesAfter} times over its {Triangles} triangles")]
    public static partial void MeshOptimized(ILogger logger, string source, int verticesBefore, int verticesAfter, long triangles, long missesBefore, long missesAfter);

    [LoggerMessage(EventId = 34, Level = LogLevel.Information, Message = "texture: {Source} has no preset in its sidecar; {Preset} taken from the material slots that bind it")]
    public static partial void PresetFromMaterial(ILogger logger, string source, TexturePreset preset);
}
