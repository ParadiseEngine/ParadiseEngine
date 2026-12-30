using Paradise.Animation;
using Paradise.Assets.Documents;
using Paradise.Assets.Gltf;
using Paradise.Assets.Project;

using Zio;

namespace Paradise.Assets.Pipeline;

public enum VerifySeverity
{
    /// <summary>Reported; does not fail the verb.</summary>
    Warning,

    Error,
}

/// <summary>One thing <c>verify</c> found, phrased for the person who must fix it.</summary>
public readonly record struct VerifyFinding(VerifySeverity Severity, UPath Path, string Message)
{
    /// <inheritdoc />
    public override string ToString() => $"{(Severity == VerifySeverity.Error ? "error" : "warning")}: {Path}: {Message}";
}

/// <summary>Checks the source tree without editing authored assets or sidecars.</summary>
/// <remarks>Model checks may refresh derived conversions; sidecar minting and reference repairs belong to tooling actions.</remarks>
public static class ProjectVerifier
{
    /// <summary>Findings, errors first.</summary>
    public static IReadOnlyList<VerifyFinding> Verify(IFileSystem fileSystem, AssetProjectLayout layout, IReadOnlyList<IAssetImporter>? importers = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(layout);

        // The ignore list is read twice: once here so the scan matches the one a build takes,
        // and once inside so an unreadable manifest is reported rather than thrown.
        AssetIgnoreRules ignore;
        try
        {
            ignore = ProjectManifest.Load(fileSystem, layout.Manifest).Ignore;
        }
        catch (ProjectManifestException)
        {
            ignore = AssetIgnoreRules.None;
        }

        return Verify(fileSystem, layout, AssetIndex.Scan(fileSystem, layout.Assets, ignore), importers);
    }

    /// <summary>As <see cref="Verify(IFileSystem, AssetProjectLayout, IReadOnlyList{IAssetImporter})"/> over an existing scan, so a build verifies the same tree it then walks and resolves references the same way.</summary>
    /// <param name="progress">Told before each source is checked; a build passes its own through so the check is not a silent stretch of it.</param>
    public static IReadOnlyList<VerifyFinding> Verify(
        IFileSystem fileSystem, AssetProjectLayout layout, AssetIndex sources, IReadOnlyList<IAssetImporter>? importers = null,
        Action<BuildProgress>? progress = null)
        => Verify(fileSystem, layout, sources, importers, progress, settled: null);

    /// <summary>A build's verify: only what can fail it, and not re-proving what the last build already did.</summary>
    /// <param name="settled">
    /// Whether a mesh, skeleton or clip document's inputs are the ones the last successful build
    /// cooked it from. Its model check is the build's own rule over those same inputs, so it
    /// passed then and would pass now; it is the check that cooks every model, a few seconds on
    /// a project with large characters. Null checks every document, with warnings, as the verb does.
    /// </param>
    internal static IReadOnlyList<VerifyFinding> Verify(
        IFileSystem fileSystem, AssetProjectLayout layout, AssetIndex sources, IReadOnlyList<IAssetImporter>? importers,
        Action<BuildProgress>? progress, Func<UPath, bool>? settled, IReadOnlySet<UPath>? selected = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(sources);

        // A build reports errors only, so a check that can only warn is skipped with the rest.
        var errorsOnly = settled is not null;
        var findings = new List<VerifyFinding>();
        if (!fileSystem.DirectoryExists(layout.Assets))
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, layout.Assets, "the assets directory does not exist"));
            return findings;
        }

        var chain = importers ?? AssetImporters.All;
        var manifest = VerifyManifest(fileSystem, layout, findings);
        var ignore = manifest?.Ignore ?? AssetIgnoreRules.None;
        if (manifest is not null) VerifyExtractKinds(layout, manifest, chain, findings);

        var context = new ReferenceContext(fileSystem, layout, sources, ignore);
        var guids = new Dictionary<Guid, UPath>();
        var cooked = new Dictionary<(UPath Source, Guid? Asset), CookedGlb?>();
        var paths = selected is null
            ? sources.Files
            : selected.Where(sources.Contains).OrderBy(path => path.FullName, StringComparer.Ordinal).ToList();
        var models = new Dictionary<UPath, IReadOnlyList<ModelAsset>?>();
        // Sidecars are counted into their asset's step rather than being steps: checking one is
        // cheap, and a progress line naming `.meta` files says nothing about where the time goes.
        var steps = progress is null ? 0 : paths.Count(path => !SidecarMeta.IsSidecarPath(path));
        var done = 0;
        foreach (var path in paths)
        {
            if (progress is not null && !SidecarMeta.IsSidecarPath(path))
            {
                progress(new BuildProgress(BuildStage.Verify, done++, steps, sources.Relative(path)));
            }

            var assetClass = AssetClassifier.Classify(layout.Assets, path, ignore);
            if (assetClass == AssetClass.Ignored) continue;

            if (AssetClassifier.NeedsSidecar(assetClass)
                && !fileSystem.FileExists(SidecarMeta.PathFor(path)))
            {
                findings.Add(new VerifyFinding(
                    VerifySeverity.Error, path,
                    "has no sidecar — run `paradise assets watch` to mint one (tooling owns sidecars: a hand-typed guid cannot be checked against anything)"));
            }

            switch (assetClass)
            {
                case AssetClass.Sidecar:
                    VerifySidecar(fileSystem, layout.Assets, ignore, path, guids, findings, chain, selected is null ? null : sources);
                    break;

                case AssetClass.Prefab:
                    VerifyDocument(fileSystem, sources, path, findings);
                    break;

                case AssetClass.Material:
                    VerifyMaterial(fileSystem, sources, path, findings);
                    break;

                case AssetClass.MeshReference when settled?.Invoke(path) != true:
                    VerifyMeshReference(fileSystem, sources, path, cooked, models, findings, errorsOnly);
                    break;

                case AssetClass.Foreign when !errorsOnly && ImporterChain.Extractor(chain, fileSystem, layout, path) is { } extractor:
                    VerifyExtracted(fileSystem, extractor, path, findings);
                    break;

                case AssetClass.Foreign when path.GetName().EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase):
                    findings.Add(new VerifyFinding(VerifySeverity.Error, path, "is KTX2, which is build output; author the PNG or JPEG it was encoded from and let the build write the KTX2"));
                    break;

                // Unclaimed files remain valid assets; lack of an importer alone is not a finding.
            }

            // References through the chain, whatever the asset: the importer that claims it reads
            // them, and the findings follow the one rule (the guid decides, the path is a hint). A
            // parse problem is not repeated here — the document's own check already said it.
            if (assetClass != AssetClass.Sidecar
                && ReferenceChain.Claim(chain, context, path) is { References.Problem: null } claimed)
            {
                findings.AddRange(ReferenceChain.Verify(context, path, claimed.References));
            }
        }

        return findings
            .OrderBy(finding => finding.Severity == VerifySeverity.Error ? 0 : 1)
            .ThenBy(finding => finding.Path.FullName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// A <c>[extract]</c> key naming a kind no extractor in this chain declares. The manifest cannot
    /// check this itself — which kinds exist depends on the chain the tool was built with — so the
    /// check lives here, where the chain is known, and a typo is still caught.
    /// </summary>
    private static void VerifyExtractKinds(AssetProjectLayout layout, ProjectManifest manifest, IReadOnlyList<IAssetImporter> importers, List<VerifyFinding> findings)
    {
        var declared = ImporterChain.ExtractKinds(importers).Select(kind => kind.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var kind in manifest.Extract.Kinds.Where(kind => !declared.Contains(kind)).OrderBy(kind => kind, StringComparer.Ordinal))
        {
            findings.Add(new VerifyFinding(
                VerifySeverity.Error, layout.Manifest,
                $"routes '{kind}' in [extract], which no importer in this build declares (it declares: {string.Join(", ", declared.OrderBy(id => id, StringComparer.Ordinal))}); nothing would ever be written there"));
        }
    }

    private static ProjectManifest? VerifyManifest(IFileSystem fileSystem, AssetProjectLayout layout, List<VerifyFinding> findings)
    {
        try
        {
            return ProjectManifest.Load(fileSystem, layout.Manifest);
        }
        catch (ProjectManifestException error)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, layout.Manifest, error.Message));
            return null;
        }
    }

    private static void VerifySidecar(
        IFileSystem fileSystem, UPath assetsRoot, AssetIgnoreRules ignore, UPath path, Dictionary<Guid, UPath> guids, List<VerifyFinding> findings,
        IReadOnlyList<IAssetImporter> importers, AssetIndex? sources = null)
    {
        var asset = SidecarMeta.AssetPathFor(path);
        if (ignore.Matches(assetsRoot, asset))
        {
            // Minted before the file was ignored, and committed while the file it describes is
            // gitignored: every other checkout sees an orphan (#203). `watch` removes it.
            findings.Add(new VerifyFinding(
                VerifySeverity.Error, path,
                $"describes '{asset.GetName()}', which [assets] ignore in project.toml excludes; delete the sidecar or run `paradise assets watch`"));
            return;
        }

        if (!fileSystem.FileExists(asset))
        {
            findings.Add(new VerifyFinding(
                VerifySeverity.Error, path,
                $"is orphaned — no '{asset.GetName()}' beside it (a move that skipped the tooling, or a deleted asset)"));
        }

        SidecarMeta meta;
        try
        {
            meta = SidecarMeta.Load(fileSystem, path);
        }
        catch (SidecarMetaException error)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, error.Message));
            return;
        }

        var sidecar = AssetSidecar.Resolve(asset, path, meta, importers);
        VerifyImporter(fileSystem, assetsRoot, sidecar, importers, findings);

        var duplicate = sources?.PathsOf(meta.Guid).FirstOrDefault(candidate => candidate != asset);
        if (duplicate is { IsNull: false } other)
        {
            findings.Add(new VerifyFinding(
                VerifySeverity.Error, path,
                $"duplicates GUID '{DocumentGuid.Format(meta.Guid)}' of '{SidecarMeta.PathFor(other)}' — identities must be unique (a copied sidecar; re-mint one of them)"));
        }
        else if (guids.TryGetValue(meta.Guid, out var first))
        {
            findings.Add(new VerifyFinding(
                VerifySeverity.Error, path,
                $"duplicates GUID '{DocumentGuid.Format(meta.Guid)}' of '{first}' — identities must be unique (a copied sidecar; re-mint one of them)"));
        }
        else
        {
            guids.Add(meta.Guid, path);
        }

        // Unknown domain: warning (a typo, or a newer pipeline's sidecar). Malformed known domain:
        // error, because the build would refuse it with less context. The recorded importer's own
        // domains first; then the chain's, since a domain another importer reads is not a typo.
        foreach (var (name, settings) in meta.Settings)
        {
            var domain = sidecar.Importer?.SettingsDomains.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal))
                ?? ImportSettings.Find(name, importers);
            if (domain is null)
            {
                findings.Add(new VerifyFinding(
                    VerifySeverity.Warning, path,
                    $"carries [{name}] settings no build step reads — a misspelled domain, or a sidecar from a newer pipeline"));
                continue;
            }

            if (domain.Problem(settings) is { } problem)
            {
                findings.Add(new VerifyFinding(VerifySeverity.Error, path, problem));
            }
            else if (name == MeshImportSettings.Domain && sidecar.Importer is { } importer && !importer.SettingsDomains.Contains(domain))
            {
                // Easily written beside the model, where [glb] optimize goes, and then nothing would say it does nothing.
                findings.Add(new VerifyFinding(
                    VerifySeverity.Warning, path,
                    $"carries [{name}] settings its importer '{importer.Name}' does not read; they belong in the sidecar of the model's {MeshReferenceDocument.MeshSuffix} or {MeshReferenceDocument.SkinnedMeshSuffix} document"));
            }
        }
    }

    /// <summary>The sidecar names its importer; a name the chain lacks is an error (a game's importer missing from the list, or a typo), and no name is a warning the tooling clears.</summary>
    private static void VerifyImporter(
        IFileSystem fileSystem, UPath assetsRoot, AssetSidecar sidecar, IReadOnlyList<IAssetImporter> importers, List<VerifyFinding> findings)
    {
        if (!fileSystem.FileExists(sidecar.Asset)) return;   // the orphan finding already covers it

        if (sidecar.ImporterUnknown)
        {
            findings.Add(new VerifyFinding(
                VerifySeverity.Error, sidecar.Path,
                $"names importer '{sidecar.ImporterName}', which this chain does not have (it has: {ImporterChain.Resolution.Known(importers)}) — a game's own importer missing from the list, or a typo"));
            return;
        }

        if (sidecar.Importer is not null) return;

        var candidate = new ImportCandidate(fileSystem, new AssetProjectLayout(assetsRoot.GetDirectory()), sidecar.Asset, sidecar);
        if (ImporterChain.Claim(importers, candidate) is { } claimant)
        {
            findings.Add(new VerifyFinding(
                VerifySeverity.Warning, sidecar.Path,
                $"names no importer; '{claimant.Name}' claims it — run `paradise assets verify --fix` (or `watch`) to record that"));
        }
    }

    /// <summary>A source container that was never extracted has nothing for the build: the mesh, materials and clips that ship are the extracted ones.</summary>
    private static void VerifyExtracted(IFileSystem fileSystem, IAssetImporter extractor, UPath path, List<VerifyFinding> findings)
    {
        if (!fileSystem.FileExists(SidecarMeta.PathFor(path))) return;   // the missing-sidecar finding already covers it
        if (!extractor.HasParts(fileSystem, path) || !extractor.HasAuthoredParts(fileSystem, path)) return;
        if (extractor.IsExtracted(fileSystem, path)) return;

        findings.Add(new VerifyFinding(
            VerifySeverity.Warning, path,
            "has not been extracted — run `paradise assets extract` on it to produce its materials, textures and prefab (the watcher mints its mesh and clips)"));
    }

    /// <summary>A document parses, its slot is its extension, and the GLB it names still has the part — by the build's own rule, so a stale document is a finding here and not a build failure later.</summary>
    /// <param name="models">Each source's models, read once per verify: reading them re-hashes the source and parses its converted GLB, and a character's clips name one source hundreds of times.</param>
    private static void VerifyMeshReference(IFileSystem fileSystem, AssetIndex sources, UPath path, Dictionary<(UPath Source, Guid? Asset), CookedGlb?> cooked, Dictionary<UPath, IReadOnlyList<ModelAsset>?> models, List<VerifyFinding> findings, bool errorsOnly)
    {
        MeshReferenceDocument document;
        try
        {
            document = MeshReferenceDocument.Load(fileSystem, path);
        }
        catch (FormatException failure)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, failure.Message));
            return;
        }

        if (MeshReferenceDocument.SlotOf(path) is { } slot && document.Slot != slot)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, $"names slot '{MeshReferenceDocument.Spell(document.Slot)}' but its extension says '{MeshReferenceDocument.Spell(slot)}'; the extension is what the build cooks to"));
            return;
        }

        // A source that resolves to nothing is the reference check's finding.
        var resolution = sources.Resolve(document.Source);
        if (!resolution.Found || !ModelSource.IsModel(resolution.Asset)) return;

        // The model the document names must be one the source holds, by its GUID: an asset
        // collection removed (or given another GUID) leaves its documents naming nothing, and so
        // does one gained or lost by a file that was one model. A renamed one is still the model;
        // only the name the document carries as a hint is behind.
        if (!models.TryGetValue(resolution.Asset, out var assets))
        {
            try
            {
                assets = ModelSource.Assets(fileSystem, resolution.Asset);
            }
            catch (InvalidDataException)
            {
                assets = null;   // the source's own problem, reported when it is built or extracted
            }

            models[resolution.Asset] = assets;
        }

        if (assets is null) return;

        if (ModelSource.AssetProblem(assets, document.Asset?.Guid) is { } modelProblem)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, $"names a model '{resolution.Path}' does not have: it {modelProblem}"));
            return;
        }

        if (document.Asset is { } named && assets.First(asset => asset.Guid == named.Guid).Name is var current && current != named.Name)
        {
            findings.Add(new VerifyFinding(
                VerifySeverity.Warning, path,
                $"in asset, the name hint says '{named.Name}' but guid '{DocumentGuid.Format(named.Guid)}' is asset collection '{current}' of '{resolution.Path}'; the guid resolves it, so this builds — run `paradise assets verify --fix` (or `watch`) to catch the name up"));
        }

        if (Cooked(fileSystem, sources, resolution.Asset, document.Asset?.Guid, cooked) is not { } glb) return;
        var missing = document.Slot switch
        {
            MeshSlot.Skeleton when glb.Skeleton is null => "has no node tree to cook a skeleton from",
            MeshSlot.Clip when MeshReferenceStep.Clip(glb, document, out var problem) is null => problem,
            _ => null,
        };
        if (missing is not null)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, $"names a part '{resolution.Path}' no longer has: it {missing}"));
            return;
        }

        var rootMotionJoint = AnimationBlob.NoRootMotion;
        if (document.Slot == MeshSlot.Clip && MeshReferenceStep.Clip(glb, document, out var clipIndex, out _) is not null)
        {
            if (MeshReferenceStep.RootMotionJoint(ReadableSidecar(fileSystem, resolution.Asset), glb, document, clipIndex, resolution.Asset, out var rootProblem) is { } joint)
            {
                rootMotionJoint = joint;
            }
            else
            {
                findings.Add(new VerifyFinding(VerifySeverity.Error, path, $"cannot cook its root motion: '{resolution.Path}' {rootProblem}"));
                return;
            }
        }

        VerifySkeletonBinding(fileSystem, sources, path, document, glb, rootMotionJoint, cooked, findings, errorsOnly);
    }

    /// <summary>The model <paramref name="source"/> cooks to, once per verify; null when it will not cook, which its own build or extract reports.</summary>
    private static CookedGlb? Cooked(IFileSystem fileSystem, AssetIndex sources, UPath source, Guid? asset, Dictionary<(UPath Source, Guid? Asset), CookedGlb?> cooked)
    {
        var key = (source, asset);
        if (cooked.TryGetValue(key, out var glb)) return glb;
        try
        {
            glb = GltfCook.Cook(GltfSceneReader.ReadGeometry(ModelSource.ReadGlb(fileSystem, source, asset: asset, index: sources)));
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException)
        {
            glb = null;
        }

        cooked[key] = glb;
        return glb;
    }

    /// <summary>
    /// A part bound to another model's skeleton binds by the build's own rule: the reference names a
    /// <c>.skeleton</c> document, and the part's joints match the skeleton's by name and parent. A
    /// dangling reference is the reference check's finding; a skeleton document that does not parse
    /// or cook is that document's own.
    /// </summary>
    private static void VerifySkeletonBinding(
        IFileSystem fileSystem, AssetIndex sources, UPath path, MeshReferenceDocument document, CookedGlb glb, int rootMotionJoint,
        Dictionary<(UPath Source, Guid? Asset), CookedGlb?> cooked, List<VerifyFinding> findings, bool errorsOnly)
    {
        if (document.Skeleton is not { } reference) return;
        var bound = sources.Resolve(reference);
        if (!bound.Found) return;

        if (MeshReferenceStep.SkeletonProblem(bound.Asset, bound.Path) is { } wrongKind)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, wrongKind));
            return;
        }

        MeshReferenceDocument skeleton;
        try
        {
            skeleton = MeshReferenceDocument.Load(fileSystem, bound.Asset);
        }
        catch (FormatException)
        {
            return;
        }

        if (skeleton.Slot != MeshSlot.Skeleton || MeshReferenceStep.IsSameModel(document, skeleton)) return;

        var model = sources.Resolve(skeleton.Source);
        if (!model.Found || !ModelSource.IsModel(model.Asset)) return;
        if (Cooked(fileSystem, sources, model.Asset, skeleton.Asset?.Guid, cooked) is not { Skeleton: { } archive }) return;

        var problems = new List<string>();
        string? note = null;
        switch (document.Slot)
        {
            case MeshSlot.SkinnedMesh when glb.Mesh.Skin is not null:
                SkeletonBinding.Mesh(glb.Mesh, glb, archive, bound.Path, problems);
                break;

            case MeshSlot.Clip when MeshReferenceStep.Clip(glb, document, out _) is { } clip:
                SkeletonBinding.Clip(clip, rootMotionJoint, glb, archive, bound.Path, problems, out _, out note);
                break;
        }

        foreach (var problem in problems)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, $"cannot bind to its skeleton: {problem}"));
        }

        if (note is not null && !errorsOnly) findings.Add(new VerifyFinding(VerifySeverity.Warning, path, note));
    }

    /// <summary>The sidecar at <paramref name="asset"/>'s, or null when it is absent or does not parse, which its own verification reports.</summary>
    private static SidecarMeta? ReadableSidecar(IFileSystem fileSystem, UPath asset)
    {
        var sidecar = SidecarMeta.PathFor(asset);
        if (!fileSystem.FileExists(sidecar)) return null;
        try
        {
            return SidecarMeta.Load(fileSystem, sidecar);
        }
        catch (SidecarMetaException)
        {
            return null;
        }
    }

    private static void VerifyMaterial(IFileSystem fileSystem, AssetIndex sources, UPath path, List<VerifyFinding> findings)
    {
        CanonicalTomlTable material;
        try
        {
            material = MaterialDocument.Load(fileSystem, path);
        }
        catch (FormatException failure)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, failure.Message));
            return;
        }

        VerifyNormalMaps(fileSystem, sources, path, material, findings);
    }

    /// <summary>A texture in a normal slot must not have its sidecar set another preset.</summary>
    /// <remarks>The runtime reads a normal map's Y from alpha, where only the normal preset puts it: any other one, linear or not, lights the surface wrongly with no other symptom.</remarks>
    private static void VerifyNormalMaps(IFileSystem fileSystem, AssetIndex sources, UPath path, CanonicalTomlTable material, List<VerifyFinding> findings)
    {
        foreach (var (key, reference) in MaterialDocument.References(material))
        {
            if (MaterialTextures.PresetOfSlot(key) != TexturePreset.Normal) continue;
            var texture = sources.Resolve(reference);
            if (!texture.Found) continue;

            var settings = ReadableSidecar(fileSystem, texture.Asset)?.Setting(TextureImportSettings.Domain);
            if (TextureImportSettings.Instance.PresetOf(settings) is not { } preset || preset == TexturePreset.Normal) continue;

            findings.Add(new VerifyFinding(
                VerifySeverity.Error, path,
                $"in {key}, binds '{texture.Path}' as a normal map, but '{SidecarMeta.PathFor(texture.Asset)}' sets {TextureImportSettings.PresetKey} = \"{TextureImportSettings.Spell(preset)}\" in [{TextureImportSettings.Domain}]; set it to \"{TextureImportSettings.Spell(TexturePreset.Normal)}\", or delete the line so the build takes it from the material"));
        }
    }

    private static void VerifyDocument(
        IFileSystem fileSystem, AssetIndex sources, UPath path, List<VerifyFinding> findings)
    {
        PrefabDocument document;
        try
        {
            document = PrefabDocumentSerializer.Load(fileSystem, path);
        }
        catch (PrefabDocumentException error)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, error.Message));
            return;
        }

        // A non-canonical document is a hand edit; the next machine write will reformat it, and
        // that diff belongs to this commit, not that one.
        var canonical = PrefabDocumentSerializer.Write(document);
        if (fileSystem.ReadAllText(path) != canonical)
        {
            findings.Add(new VerifyFinding(
                VerifySeverity.Warning, path,
                "is valid but not in canonical form; rewrite it (prefab-check --fix) so machine edits stay out of your diffs"));
        }

        foreach (var problem in MalformedReferences(path, document))
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, problem));
        }

        VerifyInstances(fileSystem, sources, path, document, findings);
    }

    /// <summary>References the walk could not read: the shape is reserved, so a table wearing it and failing to BE one must name the field rather than being skipped.</summary>
    private static IEnumerable<string> MalformedReferences(UPath path, PrefabDocument document)
    {
        foreach (var candidate in document.Objects)
        {
            foreach (var component in candidate.Components)
            {
                var name = component.Type ?? DocumentGuid.Format(component.Id);
                foreach (var (key, value) in component.Data)
                {
                    foreach (var problem in Walk(value, $"{name}.{key}")) yield return problem;
                }
            }
        }

        IEnumerable<string> Walk(object? value, string where)
        {
            switch (value)
            {
                case CanonicalInlineTable table when table.Count > 0 && AssetReferenceCodec.IsWrittenInline(table):
                    if (AssetReferenceCodec.TryRead(table, out _)) break;

                    var reported = Problem(table, where);
                    if (reported is not null) yield return reported;
                    break;

                case CanonicalTomlTable nested:
                    foreach (var (key, member) in nested)
                    {
                        foreach (var problem in Walk(member, $"{where}.{key}")) yield return problem;
                    }

                    break;

                case IReadOnlyList<object> list:
                    for (var i = 0; i < list.Count; i++)
                    {
                        foreach (var problem in Walk(list[i], $"{where}[{i}]")) yield return problem;
                    }

                    break;
            }
        }

        string? Problem(CanonicalInlineTable table, string where)
        {
            try
            {
                AssetReferenceCodec.Read(table, $"in {where}", message => new PrefabDocumentException(path.FullName, message));
                return null;
            }
            catch (PrefabDocumentException error)
            {
                return error.Message;
            }
        }
    }

    private static void VerifyInstances(
        IFileSystem fileSystem, AssetIndex sources, UPath path, PrefabDocument document, List<VerifyFinding> findings)
    {
        if (!document.Objects.Any(o => o.Prefab is not null || o.Target is not null)) return;

        var result = PrefabResolver.Resolve(document, reference =>
        {
            try
            {
                var resolution = sources.Resolve(reference);
                return resolution.Found ? PrefabDocumentSerializer.Load(fileSystem, resolution.Asset) : null;
            }
            catch (PrefabDocumentException)
            {
                return null;   // reported against the prefab itself
            }
        });

        foreach (var error in result.Errors)
        {
            findings.Add(new VerifyFinding(VerifySeverity.Error, path, error.Message));
        }
    }
}
