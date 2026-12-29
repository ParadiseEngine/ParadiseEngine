using System.Numerics;
using System.Security.Cryptography;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Paradise.Assets.Documents;
using Paradise.Assets.Gltf;
using Paradise.Assets.Mesh;
using Paradise.Assets.Project;
using Paradise.Authoring;

using Zio;

namespace Paradise.Assets.Pipeline;

/// <summary>What one <c>extract</c> did: the authored files it wrote, the ones it left because they were the author's, and what stopped it.</summary>
/// <param name="HasAuthoredParts">Whether the model source holds anything only the verb writes — glTF materials or embedded images — as read on this run, so a caller need not parse it again to know whether to offer <c>extract</c>.</param>
public sealed record ExtractResult(
    bool Succeeded,
    IReadOnlyList<string> Errors,
    IReadOnlyList<ExtractedFile> Written,
    IReadOnlyList<string> Kept,
    IReadOnlyList<string> Warnings,
    bool HasAuthoredParts = false)
{
    /// <summary>What an importer that reads no container returns: a success that did nothing, since being asked is not an error.</summary>
    public static ExtractResult NothingToExtract { get; } = new(true, [], [], [], []);
}

/// <summary>A file <c>extract</c> wrote, and why when it was not a first write: the path stays a path, so a consumer that resolves it never sees the note.</summary>
/// <param name="Path">Relative to <c>assets/</c>.</param>
public sealed record ExtractedFile(string Path, string? Note = null)
{
    public override string ToString() => Note is null ? Path : $"{Path} ({Note})";
}

/// <summary>Which side wins when both the model source and an extracted document changed since their last sync; the default is to refuse and say so.</summary>
public enum ConflictResolution
{
    Refuse,
    TakeSource,
    TakeDocument,
}

/// <summary>
/// The <c>extract</c> verb creates assets under the configured extraction routes — a mesh,
/// skeleton and clip reference document per part the build cooks from it, a material document
/// per glTF material, the embedded textures as files — and a prefab that wires them together.
/// The source stays the one source of its geometry; everything downstream references the
/// documents. A source that is not glTF is read through its converted GLB.
/// </summary>
/// <remarks>
/// <para>
/// The reference documents are tool-owned and carry no author work, so the watcher mints them
/// for a new or re-exported source (<see cref="MintReferences"/>). Materials, textures and the
/// prefab are the author's from the moment they are written, so those are this verb's alone:
/// a build doing that per save would edit committed files under an author. Idempotent: a second
/// run writes nothing and reports what it kept. A file this verb did not create is adopted when
/// it holds what the source extracts to, and is otherwise refused — not recorded, not overwritten,
/// not bound — until the author deletes it or names a side with a flag.
/// </para>
/// <para>
/// A material or image has two sides that can change under each other, so its entry is recorded
/// with a FINGERPRINT of each as of the last sync — the source side is the hash of what the
/// source would extract to now, the document side comparable material values or raw image bytes — and the next
/// run tells "the source was re-exported" from "the author edited the document": the first
/// re-extracts, the second is the document's to keep, and both at once is a conflict the author
/// resolves by name. The source itself is never written: the DCC owns its file.
/// </para>
/// </remarks>
public static partial class AssetExtractor
{
    public static ExtractResult Extract(
        IFileSystem fileSystem,
        AssetProjectLayout layout,
        UPath source,
        IReadOnlyList<IAssetImporter>? importers = null,
        ConflictResolution resolution = ConflictResolution.Refuse,
        ILogger? logger = null,
        bool generatePrefab = true,
        SidecarMaintainer? maintainer = null,
        AssetIndex? index = null,
        ReferenceGraph? references = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(layout);
        source.AssertAbsolute(nameof(source));

        var chain = importers ?? AssetImporters.All;
        var log = logger ?? NullLogger.Instance;
        var run = new Run(fileSystem, layout, source, chain, resolution, log, generatePrefab, referencesOnly: false, maintainer, index, references);
        return run.Execute();
    }

    /// <summary>Whether the GLB holds anything only the verb writes — glTF materials or embedded images; the reference documents the watcher mints are not that.</summary>
    public static bool HasAuthoredParts(byte[] glb)
    {
        ArgumentNullException.ThrowIfNull(glb);
        try
        {
            if (GltfSceneReader.ReadGeometry(glb, generateTangents: false).Materials.Length > 0) return true;
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException)
        {
            return false;   // the build's or extract's error to name
        }

        return GlbTextureRewriter.TryListEmbedded(glb, "", out var embedded, out _) && embedded.Count > 0;
    }

    /// <summary>
    /// Only the mesh, skeleton and clip reference documents, for the watcher: they carry no author
    /// work, so minting them on a save is the same class of action as minting a sidecar. Nothing
    /// an author edits is touched, and a foreign document is reported, never overwritten.
    /// </summary>
    /// <param name="maintainer">The one minting authority: the watcher's own, so a document re-minted inside the quarantine window gets its held identity back. A caller with no watcher alive passes none and one is made for the run.</param>
    /// <param name="index">The current asset inventory; refreshed in place as extraction creates or removes documents.</param>
    /// <param name="references">The current reference graph; limits removed-model checks to this source's dependents.</param>
    public static ExtractResult MintReferences(
        IFileSystem fileSystem,
        AssetProjectLayout layout,
        UPath source,
        IReadOnlyList<IAssetImporter>? importers = null,
        ILogger? logger = null,
        SidecarMaintainer? maintainer = null,
        AssetIndex? index = null,
        ReferenceGraph? references = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(layout);
        source.AssertAbsolute(nameof(source));

        var run = new Run(fileSystem, layout, source, importers ?? AssetImporters.All, ConflictResolution.Refuse, logger ?? NullLogger.Instance, generatePrefab: false, referencesOnly: true, maintainer, index, references);
        return run.Execute();
    }

    /// <summary>Where one model source's extraction writes each kind, resolved once per run.</summary>
    private sealed record ExtractDirectories(UPath Meshes, UPath Skeletons, UPath Animations, UPath Materials, UPath Textures, UPath Prefabs);

    private sealed class Run(IFileSystem fileSystem, AssetProjectLayout layout, UPath sourcePath, IReadOnlyList<IAssetImporter> chain, ConflictResolution resolution, ILogger log, bool generatePrefab, bool referencesOnly, SidecarMaintainer? sharedMaintainer, AssetIndex? scanned, ReferenceGraph? references)
    {
        private readonly List<string> _errors = [];
        private readonly List<ExtractedFile> _written = [];
        private readonly List<string> _kept = [];
        private readonly List<string> _warnings = [];
        private readonly List<UPath> _minted = [];

        private readonly HashSet<UPath> _removed = [];

        private ExtractSettings _extract = ExtractSettings.None;

        /// <summary>The model being extracted: one asset of a source holding several, or null for a source that is one model.</summary>
        private ModelAsset? _asset;

        /// <summary>The current model's images the converted source embeds as the very bytes of a file it read, by image index: that file is the image, so it binds rather than extracts.</summary>
        private readonly Dictionary<int, string> _dependencyImages = [];

        private readonly HashSet<UPath> _createdImages = [];

        public ExtractResult Execute()
        {
            if (!sourcePath.IsInDirectory(layout.Assets, recursive: true)) return Fail($"'{sourcePath}' is not under {layout.Assets}; extract works on assets only");
            if (!fileSystem.FileExists(sourcePath)) return Fail($"'{sourcePath}' does not exist");
            if (!ModelSource.IsModel(sourcePath)) return Fail($"'{sourcePath.GetName()}' is not a model source; extract reads {string.Join(", ", ModelSource.Extensions)}");

            ProjectManifest manifest;
            try
            {
                manifest = ProjectManifest.Load(fileSystem, layout.Manifest);
            }
            catch (ProjectManifestException error)
            {
                return Fail(error.Message);
            }

            _extract = manifest.Extract;
            if (scanned is not null && scanned.Root != layout.Assets) throw new ArgumentException($"the index is of {scanned.Root}, not {layout.Assets}", nameof(scanned));
            var index = scanned ?? AssetIndex.Scan(fileSystem, layout.Assets, manifest.Ignore);
            var sidecarPath = SidecarMeta.PathFor(sourcePath);
            if (!fileSystem.FileExists(sidecarPath)) return Fail($"'{index.Relative(sourcePath)}' has no sidecar yet; run `paradise assets watch` (or `verify --fix`) to mint one, then extract");
            var directories = Directories(GlbImportSettings.ReadExtraction(SidecarMeta.Load(fileSystem, sidecarPath)), manifest);

            // Sidecars for what is written are minted as it is written: the materials name the
            // extracted textures by guid, and the prefab names everything by guid. Through the
            // caller's maintainer when there is one — a second authority with its own quarantine
            // memory would mint a fresh identity for a document the watcher is holding.
            var maintainer = sharedMaintainer ?? new SidecarMaintainer(fileSystem, layout, log, ignore: manifest.Ignore, importers: chain);
            AssetIndex Rescan()
            {
                foreach (var path in _removed)
                {
                    index.Remove(path);
                    index.Remove(SidecarMeta.PathFor(path));
                    references?.Remove(path);
                }
                _removed.Clear();
                foreach (var path in _minted)
                {
                    maintainer.Ensure(path);
                    index.Refresh(fileSystem, path, manifest.Ignore);
                }
                _minted.Clear();
                return index;
            }

            IReadOnlyList<ModelAsset> assets;
            try
            {
                assets = ModelSource.Assets(fileSystem, sourcePath, log);
            }
            catch (InvalidDataException error)
            {
                return Fail($"{index.Relative(sourcePath)}: {error.Message}");
            }

            // A source with asset collections is one model per collection, each extracted as a
            // model of its own is: recorded under its asset's GUID, and a new document named by
            // the collection. A renamed collection keeps its GUID, so it keeps every document.
            IReadOnlyList<ModelAsset?> models = assets.Count == 0 ? [null] : [.. assets];
            RemoveMissingModels(index, sidecarPath, [.. models.Select(model => model?.Guid)]);
            index = Rescan();
            foreach (var asset in models)
            {
                _asset = asset;
                _modelErrors = _errors.Count;
                _dependencyImages.Clear();
                Model(ref index, Rescan, sidecarPath, directories);
            }

            return Finish();
        }

        /// <summary>Extracts the current model: its documents always, and unless only references are minted, its textures, materials and prefab seed.</summary>
        private void Model(ref AssetIndex index, Func<AssetIndex> rescan, UPath sidecarPath, ExtractDirectories directories)
        {
            var meta = SidecarMeta.Load(fileSystem, sidecarPath);
            var settings = GlbImportSettings.ReadExtraction(meta, _asset?.Guid);
            var stem = _asset?.Name ?? Path.GetFileNameWithoutExtension(sourcePath.GetName());

            byte[] bytes;
            try
            {
                bytes = ModelSource.ReadGlb(fileSystem, sourcePath, log, _asset?.Guid, index);
            }
            catch (InvalidDataException error)
            {
                _errors.Add($"{Label(index)}: {error.Message}");
                return;
            }

            var images = settings.Images.ToList();
            if (!referencesOnly)
            {
                Textures(index, directories.Textures, stem, bytes, settings, out images);
                index = rescan();
                if (Failed)
                {
                    Save(index, sidecarPath, settings with { Images = images });
                    return;
                }
            }

            GltfAsset asset;
            CookedGlb cooked;
            try
            {
                asset = GltfSceneReader.ReadGeometry(bytes);
                _hasAuthoredParts |= asset.Materials.Length > 0 || (GlbTextureRewriter.TryListEmbedded(bytes, stem, out var embeddedImages, out _) && embeddedImages.Count > 0);
                cooked = GltfCook.Cook(asset);
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                _errors.Add($"{Label(index)}: {error.Message}");
                Save(index, sidecarPath, settings with { Images = images });
                return;
            }

            // A still-present model may regain its geometry; keep moved document identities
            // while it is empty. Removed models were already reconciled before this step.
            if (referencesOnly && cooked.Mesh.Draws.Count == 0 && cooked.Skeleton is null && cooked.Clips.Count == 0) return;

            var recorded = settings;
            var source = new AssetReference(meta.Guid, index.Relative(sourcePath));
            var skeleton = cooked.Skeleton is null ? null : Document(index, Target(index, recorded.Skeleton, directories.Skeletons / $"{stem}.skeleton"), new MeshReferenceDocument(source, MeshSlot.Skeleton, Asset: _asset), recorded.Skeleton);
            // An animation-only source (a BVH, a rig exported without its body) has nothing to draw:
            // its skeleton and clips are the whole extraction, with no mesh document or prefab.
            var drawable = cooked.Mesh.Draws.Count > 0;
            var mesh = drawable ? MeshDocument(ref index, rescan, directories.Meshes, stem, source, cooked, recorded.Mesh, skeleton) : null;
            var clips = Clips(index, directories.Animations, stem, source, cooked, recorded);
            if (referencesOnly)
            {
                index = rescan();
                var minted = Identified(index, recorded with { Mesh = mesh, Skeleton = skeleton, Clips = clips });
                ReportUnresolved(index, minted);
                // Every drain of a model source comes through here; the steady state must not touch the sidecar.
                if (!Same(minted, recorded)) Save(index, sidecarPath, minted);
                return;
            }

            var boundBefore = Bound(index, recorded.Materials);
            var materials = Materials(index, directories.Materials, stem, bytes, asset, recorded, images);

            index = rescan();
            RecordPresets(index, images, boundBefore, Bound(index, materials));
            var extraction = new ModelExtraction(settings.Directory, mesh, skeleton, clips, materials, images) { Asset = _asset?.Guid };
            ReportUnresolved(index, extraction);
            if (Failed)
            {
                Save(index, sidecarPath, extraction);
                return;
            }

            var prefab = directories.Prefabs / $"{stem}.prefab";
            if (generatePrefab && drawable)
            {
                if (Seed(index, layout, prefab, stem, Identified(index, extraction), cooked)) index = rescan();

                // The prefab is the one kind the record does not carry, so nothing downstream would
                // notice it landed where the scan cannot see it — an ignored folder, or one spelled
                // with another case. It would have no identity, so nothing could ever reference it,
                // and the run would report success.
                //
                // Keyed on the FILE being there, not on this run having written it: a prefab an
                // earlier run left in a folder the scan ignores is exactly as unusable, and Seed
                // declines for it. Seed also declines when a prefab ELSEWHERE already places the
                // mesh — that leaves nothing at this path, which is why the file test is the one
                // that tells the two apart.
                if (fileSystem.FileExists(prefab) && index.IdentityOf(prefab) is null)
                {
                    Unresolved(index, "extract.prefabs", index.Relative(prefab));
                }
            }

            Save(index, sidecarPath, extraction);

            // The source's own external files — images, a .gltf's buffers — by identity: the
            // sidecar records each slot the source names, so a moved file is still followed.
            MeshReferences.Apply(fileSystem, sourcePath, MeshReferences.Reconcile(fileSystem, index, sourcePath));
        }

        /// <summary>Removes tool-owned documents and extraction records for models the source no longer holds.</summary>
        private void RemoveMissingModels(AssetIndex index, UPath sidecarPath, IReadOnlyList<Guid?> models)
        {
            if (!ModelSource.CanHoldAssets(sourcePath)) return;
            var meta = SidecarMeta.Load(fileSystem, sidecarPath);

            // Older extractions forgot removed models without deleting their documents. Read the
            // documents themselves: the record may be gone, or its path may now name another source.
            var candidates = references is null ? index.Files : references.DependentFilesOf(meta.Guid);
            foreach (var path in candidates)
            {
                if (!MeshReferenceDocument.IsMeshReferencePath(path) || index.IsIgnored(path) || !fileSystem.FileExists(path)) continue;
                MeshReferenceDocument document;
                try
                {
                    document = MeshReferenceDocument.Load(fileSystem, path);
                }
                catch (Exception error) when (error is FormatException or IOException)
                {
                    // An unreadable document cannot prove ownership; verify still reports it.
                    continue;
                }

                if (document.Source.Guid != meta.Guid || models.Contains(document.Asset?.Guid)) continue;
                fileSystem.DeleteFile(path);
                var sidecar = SidecarMeta.PathFor(path);
                if (fileSystem.FileExists(sidecar)) fileSystem.DeleteFile(sidecar);
                _removed.Add(path);
                _written.Add(new ExtractedFile(index.Relative(path), "removed: the source no longer holds this model"));
            }

            var record = ExtractionRecord.Read(meta);
            var remaining = record.Parts.Where(part => models.Contains(part.Asset)).ToList();
            if (remaining.Count == record.Parts.Count) return;

            // Materials, textures and prefab seeds are authored assets, not disposable references.
            ExtractionRecord.Write(meta, ExtractionRecord.WrittenBy(meta) ?? GlbImportSettings.GlbImporterName, record with { Parts = remaining });
            meta.Save(fileSystem, sidecarPath);
        }

        /// <summary>The source as a message names it: with the asset for one model of several.</summary>
        private string Label(AssetIndex index) => _asset is null ? index.Relative(sourcePath) : $"{index.Relative(sourcePath)} [{_asset.Name}]";

        /// <summary>How many errors the run had when the current model started: one model's failure does not stop the next.</summary>
        private int _modelErrors;

        /// <summary>Whether the current model has an error of its own. On one the record is still saved on the way out: the entries that resolved were already written, and a sidecar that does not say so reports them as conflicts the author never made on the retry; a refused image or material keeps its last sync, so it re-detects, and a refused document keeps its last reference, so it is still followed.</summary>
        private bool Failed => _errors.Count > _modelErrors;

        private static bool Same(ModelExtraction a, ModelExtraction b)
            => a.Mesh == b.Mesh && a.Skeleton == b.Skeleton && a.Directory == b.Directory
                && a.Clips.SequenceEqual(b.Clips) && a.Materials.SequenceEqual(b.Materials) && a.Images.SequenceEqual(b.Images);

        /// <summary>
        /// Records what resolved. An entry the scan could not give a guid is DROPPED rather than
        /// written — the reference codec throws on one — but the rest is still saved, because the
        /// files it names were written and a sidecar that does not say so reports them as conflicts
        /// the author never made on the retry. Reporting happens here too: the abort paths reach
        /// Save without having called ReportUnresolved, and silence would be worse than the throw
        /// this guard replaced.
        /// </summary>
        private void Save(AssetIndex index, UPath sidecarPath, ModelExtraction extraction)
        {
            var identified = Identified(index, extraction);
            ReportUnresolved(index, identified);

            var meta = SidecarMeta.Load(fileSystem, sidecarPath);
            GlbImportSettings.WriteExtraction(meta, Resolved(identified));
            meta.Save(fileSystem, sidecarPath);
        }

        /// <summary>The record with every entry the scan could not identify removed, so what is written can be.</summary>
        private static ModelExtraction Resolved(ModelExtraction extraction) => extraction with
        {
            Mesh = extraction.Mesh is { Guid: var m } && m == Guid.Empty ? null : extraction.Mesh,
            Skeleton = extraction.Skeleton is { Guid: var s } && s == Guid.Empty ? null : extraction.Skeleton,
            Clips = [.. extraction.Clips.Where(clip => clip.Reference.Guid != Guid.Empty)],
            Materials = [.. extraction.Materials.Where(material => material.Entry.Reference.Guid != Guid.Empty)],
            Images = [.. extraction.Images.Where(image => image.Entry.Reference.Guid != Guid.Empty)],
        };

        /// <summary>
        /// Reports every extracted file the index cannot identify.
        /// The file was written where the index does not carry it, and both the prefab's slots and
        /// the sidecar's record need the identity — so this is said plainly here rather than thrown
        /// out of the reference codec further down. The usual cause is an <c>[extract]</c> directory
        /// the tree does not spell that way: on a case-insensitive filesystem <c>models</c> and
        /// <c>Models</c> are one folder but two index keys.
        /// </summary>
        private void ReportUnresolved(AssetIndex index, ModelExtraction extraction)
        {
            foreach (var (where, reference) in Identified(index, extraction).Entries().Where(entry => entry.Reference.Guid == Guid.Empty))
            {
                Unresolved(index, where, reference.Path);
            }
        }

        /// <summary>Deduplicated: Save reports as well as the run, so an abort path that already named one does not say it twice.</summary>
        private void Unresolved(AssetIndex index, string where, string path)
        {
            var message = $"{Label(index)}: {where} wrote '{path}', which no asset under assets/ carries; check the directory `[extract]` names for it — the spelling, its case included, has to match the tree";
            if (!_errors.Contains(message)) _errors.Add(message);
        }

        private ExtractDirectories Directories(ModelExtraction settings, ProjectManifest manifest)
        {
            // The sidecar's own `extract` names ONE folder for everything this source writes and
            // outranks the manifest's per-kind keys: it is the more specific directive of the two.
            UPath For(string kind)
            {
                var relative = settings.Directory ?? manifest.Extract.DirectoryFor(kind, GlbImporter.DeclaredKinds);
                return relative is null ? sourcePath.GetDirectory() : (layout.Assets / relative).ToAbsolute();
            }

            return new ExtractDirectories(
                For(ExtractKind.Meshes),
                For(ExtractKind.Skeletons),
                For(ExtractKind.Animations),
                For(ExtractKind.Materials),
                For(ExtractKind.Textures),
                For(ExtractKind.Prefabs));
        }

        /// <summary>
        /// Embedded images become files in the texture extraction directory; the source keeps embedding them, and the record's
        /// image entries are what materials bind through. Each is an entry under the sync rule like
        /// a blob, so a re-export with new pixels re-extracts, and a file that is not this source's —
        /// another source's, or the author's — is refused rather than recorded. An image whose bytes
        /// are those of a file the conversion read (a <c>.blend</c>'s external texture, which the GLB
        /// export embeds as it is) is that file: it is bound, not copied, and nothing is recorded for it.
        /// </summary>
        private void Textures(AssetIndex index, UPath directory, string stem, byte[] bytes, ModelExtraction recorded, out List<ModelExtraction.NamedEntry> images)
        {
            images = [];
            if (!GlbTextureRewriter.TryListEmbedded(bytes, stem, out var embedded, out var problem))
            {
                _errors.Add($"{Label(index)}: {problem}");
                return;
            }

            images = recorded.Images.ToList();
            if (embedded.Count == 0) return;

            var readFiles = DependencyFiles(index, bytes);
            foreach (var image in embedded)
            {
                if (image.IsKtx2)
                {
                    _errors.Add($"{Label(index)}: image #{image.Index} is KTX2; an authored texture is a PNG or JPEG, and KTX2 is build output — re-export with the source image");
                    continue;
                }

                if (readFiles.TryGetValue(Fingerprint(image.Bytes), out var file))
                {
                    _dependencyImages[image.Index] = file;
                    images.RemoveAll(i => i.Index == image.Index);
                    continue;
                }

                var previous = recorded.Images.FirstOrDefault(i => i.Index == image.Index)?.Entry;
                var path = Target(index, previous?.Reference, directory / $"{stem}_{image.Index}{image.SourceExtension}");
                if (!fileSystem.FileExists(path)) _createdImages.Add(path);
                var entry = Blob(index, path, image.Bytes, previous, "image");
                images.RemoveAll(i => i.Index == image.Index);
                if (entry is not null) images.Add(new ModelExtraction.NamedEntry(image.Index, ImageSlot(image.Index), entry));
            }
        }

        /// <summary>Records what each extracted image holds, as the model's materials bind it, in the image's sidecar.</summary>
        /// <remarks>
        /// Written for an image this run created, and changed only where the sidecar still says what the
        /// materials needed before this run: that is this method's own answer, which a re-export that moved
        /// the image to another slot made stale. Any other preset is the author's.
        /// </remarks>
        private void RecordPresets(AssetIndex index, IReadOnlyList<ModelExtraction.NamedEntry> images, MaterialTextures before, MaterialTextures after)
        {
            foreach (var image in images)
            {
                var path = PathOf(index, image);
                if (index.IdentityOf(path) is not { } texture || after.PresetOf(texture) is not { } wanted) continue;
                if (AssetSidecar.TryLoad(fileSystem, path, chain) is not { Importer: { } importer } sidecar
                    || !importer.SettingsDomains.Contains(TextureImportSettings.Instance)) continue;

                var settings = sidecar.Setting(TextureImportSettings.Domain);
                var current = TextureImportSettings.Instance.PresetOf(settings);
                var ours = settings is null ? _createdImages.Contains(path) : current is not null && current == before.PresetOf(texture);
                if (!ours || current == wanted) continue;

                sidecar.Meta.SetSetting(TextureImportSettings.Domain, new CanonicalTomlTable { { TextureImportSettings.PresetKey, TextureImportSettings.Spell(wanted) } });
                sidecar.Meta.Save(fileSystem, sidecar.Path);
                if (current is { } stale)
                {
                    _written.Add(new ExtractedFile(
                        index.Relative(sidecar.Path),
                        $"updated: preset '{TextureImportSettings.Spell(stale)}' is '{TextureImportSettings.Spell(wanted)}' now, as the source's materials bind the image"));
                }
            }
        }

        private MaterialTextures Bound(AssetIndex index, IReadOnlyList<ModelExtraction.NamedEntry> materials)
            => MaterialTextures.Read(fileSystem, materials.Select(material => PathOf(index, material)));

        private static UPath PathOf(AssetIndex index, ModelExtraction.NamedEntry named)
            => Target(index, named.Entry.Reference, index.Root / named.Entry.Reference.Path);

        private static string ImageSlot(int imageIndex) => $"images[{imageIndex}]";

        /// <summary>The files under <c>assets/</c> with an identity that the conversion stamped as read, by SHA-256: an embedded image with one of these hashes is that file.</summary>
        private Dictionary<string, string> DependencyFiles(AssetIndex index, byte[] bytes)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dependency in BlenderModelConverter.StampedDependencies(bytes))
            {
                if (MeshContainer.AssetPathFor(index.Relative(sourcePath), dependency.Path) is { } path && index.IdentityOf(index.Root / path) is not null)
                {
                    files.TryAdd(dependency.Sha256, path);
                }
            }

            return files;
        }

        /// <summary>
        /// The geometry document: a <c>.skinnedmesh</c> naming its skeleton when the model has a
        /// skin, a <c>.mesh</c> otherwise. The model decides the kind, so a recorded document of the
        /// OTHER kind (a rig added or removed in the DCC, or a tree from before skinned meshes were
        /// their own kind) is replaced under a fresh identity and the stale one removed — a
        /// reference to it is then a verify finding rather than a silently wrong blob, and the
        /// referencing prefab has to change anyway, since a rigged mesh is a different component.
        /// </summary>
        private AssetReference? MeshDocument(ref AssetIndex index, Func<AssetIndex> rescan, UPath directory, string stem, AssetReference source, CookedGlb cooked, AssetReference? recorded, AssetReference? skeleton)
        {
            var skinned = cooked.Mesh.Layout == MeshVertexLayout.Skinned;
            var slot = skinned ? MeshSlot.SkinnedMesh : MeshSlot.Mesh;
            var fallback = directory / (stem + MeshReferenceDocument.SuffixOf(slot));

            var target = Target(index, recorded, fallback);
            if (MeshReferenceDocument.SlotOf(target) != slot)
            {
                if (fileSystem.FileExists(target))
                {
                    fileSystem.DeleteFile(target);
                    var meta = SidecarMeta.PathFor(target);
                    if (fileSystem.FileExists(meta)) fileSystem.DeleteFile(meta);
                    _removed.Add(target);
                    _written.Add(new ExtractedFile(index.Relative(target), $"removed: the source is {(skinned ? "skinned" : "rigid")} now, so its document is a {MeshReferenceDocument.SuffixOf(slot)}"));
                }

                recorded = null;
                target = fallback;
            }

            if (!skinned) return Document(index, target, new MeshReferenceDocument(source, MeshSlot.Mesh, Asset: _asset), recorded);

            if (skeleton is null)
            {
                _errors.Add($"{Label(index)}: has a skin but no node tree to cook a skeleton from, so no skinned mesh document can name one");
                return recorded;
            }

            // The document names the skeleton by GUID, so a skeleton minted a moment ago has to be
            // identified before the document that names it is written.
            if (skeleton.Guid == Guid.Empty)
            {
                index = rescan();
                skeleton = Identified(index, skeleton);
            }

            // Still nothing carrying it: the skeleton landed where the scan does not see it — an
            // `[extract]` directory the tree ignores, or spells with another case. Writing the
            // document anyway throws out of the reference codec, naming neither the source nor the
            // directory, and the watcher drains without a try/catch, so that reaches a save. The
            // skeleton's own entry is unresolved too, which is what ReportUnresolved names.
            if (skeleton.Guid == Guid.Empty) return recorded;

            return Document(index, target, new MeshReferenceDocument(source, MeshSlot.SkinnedMesh, Skeleton: skeleton, Asset: _asset), recorded);
        }

        /// <summary>Where a recorded entry's document is NOW, by identity — a moved file is re-synced in place, not abandoned for a fresh one beside the source; <paramref name="fallback"/> when nothing carries the guid.</summary>
        private static UPath Target(AssetIndex index, AssetReference? recorded, UPath fallback)
        {
            if (recorded is null) return fallback;
            var resolution = index.Resolve(recorded);
            return resolution.Status is ReferenceStatus.Resolved or ReferenceStatus.Stale ? resolution.Asset : fallback;
        }

        /// <summary>
        /// Each clip the model has now, paired with the document that already stands for it: by
        /// name when the model has that name once, else by the hash the document recorded (the DCC
        /// renamed it), else by index (the DCC renamed AND edited it). What pairs with nothing
        /// gets a new document; a reorder or rename updates the one it has, under its guid.
        /// </summary>
        private List<ModelExtraction.NamedReference> Clips(AssetIndex index, UPath directory, string stem, AssetReference source, CookedGlb cooked, ModelExtraction recorded)
        {
            var previous = recorded.Clips
                .Select(clip => (clip, Path: Target(index, clip.Reference, UPath.Empty), Existing: (MeshReferenceDocument?)null))
                .Where(pair => pair.Path != UPath.Empty && fileSystem.FileExists(pair.Path))
                .Select(pair =>
                {
                    try { return pair with { Existing = MeshReferenceDocument.Load(fileSystem, pair.Path) }; }
                    catch (FormatException) { return pair; }
                })
                .ToList();

            var hashes = cooked.Clips.Select(GltfCook.ClipFingerprint).ToList();
            var unpaired = previous.ToList();
            var pairing = new (UPath Path, string? Reason, AssetReference Recorded)?[cooked.Clips.Count];
            for (var i = 0; i < cooked.Clips.Count; i++)
            {
                var name = cooked.Clips[i].Name;
                if (cooked.Clips.Count(c => c.Name == name) != 1) continue;
                var byName = unpaired.FindIndex(p => p.clip.Name == name);
                if (byName < 0) continue;
                pairing[i] = (unpaired[byName].Path, unpaired[byName].clip.Index == i ? null : "reordered in the source", unpaired[byName].clip.Reference);
                unpaired.RemoveAt(byName);
            }

            for (var i = 0; i < cooked.Clips.Count; i++)
            {
                if (pairing[i] is not null) continue;
                var byHash = unpaired.FindIndex(p => p.Existing?.Hash == hashes[i]);
                if (byHash < 0) continue;
                pairing[i] = (unpaired[byHash].Path, $"renamed in the source from '{unpaired[byHash].clip.Name}'", unpaired[byHash].clip.Reference);
                unpaired.RemoveAt(byHash);
            }

            for (var i = 0; i < cooked.Clips.Count; i++)
            {
                if (pairing[i] is not null) continue;
                var byIndex = unpaired.FindIndex(p => p.clip.Index == i);
                if (byIndex < 0) continue;
                pairing[i] = (unpaired[byIndex].Path, $"renamed and re-exported in the source from '{unpaired[byIndex].clip.Name}'", unpaired[byIndex].clip.Reference);
                unpaired.RemoveAt(byIndex);
            }

            var names = new UniqueNames();
            var result = new List<ModelExtraction.NamedReference>();
            for (var i = 0; i < cooked.Clips.Count; i++)
            {
                var clip = cooked.Clips[i];
                var name = names.Mint(clip.Name, i);
                var path = pairing[i]?.Path ?? directory / $"{stem}.{name}.anim";
                var wanted = new MeshReferenceDocument(source, MeshSlot.Clip, clip.Name, i, hashes[i], Asset: _asset);
                if (Document(index, path, wanted, pairing[i]?.Recorded, pairing[i]?.Reason) is { } reference)
                {
                    result.Add(new ModelExtraction.NamedReference(i, name, reference));
                }
            }

            return result;
        }

        /// <summary>
        /// A mesh reference document is tool-owned: written when missing, rewritten when the source
        /// changed what it names (a clip renamed or reordered), left alone when it already says
        /// so. One that names ANOTHER source, or does not parse, is not this source's to overwrite —
        /// refused until the author deletes it or passes <c>--take-source</c>; the record keeps
        /// naming what it named, so the file is still followed and the source still reads as minted.
        /// </summary>
        private AssetReference? Document(AssetIndex index, UPath path, MeshReferenceDocument wanted, AssetReference? recorded, string? why = null)
        {
            var relative = index.Relative(path);
            if (!fileSystem.FileExists(path))
            {
                Write(index, path, wanted.WriteBytes());
                return Reference(index, path);
            }

            MeshReferenceDocument? existing;
            try
            {
                existing = MeshReferenceDocument.Load(fileSystem, path);
            }
            catch (FormatException)
            {
                existing = null;
            }

            if (existing is not null && existing.Source.Guid == wanted.Source.Guid && existing.Asset?.Guid == wanted.Asset?.Guid && existing.Slot == wanted.Slot)
            {
                wanted = KeepSharedSkeleton(index, existing, wanted);
                if (existing != wanted)
                {
                    // Written under the file name it has: a renamed collection keeps its documents.
                    var renamed = existing.Asset is { } before && wanted.Asset is { } after && before.Name != after.Name
                        ? $"updated: asset collection '{before.Name}' is named '{after.Name}' now"
                        : null;
                    fileSystem.WriteAllBytes(path, wanted.WriteBytes());
                    _written.Add(new ExtractedFile(relative, why ?? renamed ?? "updated: the source changed what it names"));
                }
                else
                {
                    _kept.Add(relative);
                }

                return Reference(index, path);
            }

            if (resolution == ConflictResolution.TakeSource)
            {
                fileSystem.WriteAllBytes(path, wanted.WriteBytes());
                _written.Add(new ExtractedFile(relative, "existed and was not this source's: took the source's"));
                return Reference(index, path);
            }

            _errors.Add(existing is null
                ? $"{relative}: exists and is not a readable mesh reference; delete it, or re-run with `--take-source` to overwrite it"
                : existing.Source.Guid == wanted.Source.Guid
                    ? $"{relative}: names {(existing.Asset is null ? "the whole of the source" : $"its asset {existing.Asset}")}, not {(wanted.Asset is null ? "the whole source" : $"asset {wanted.Asset}")}; delete it, or re-run with `--take-source` to overwrite it"
                    : $"{relative}: names '{existing.Source.Path}', not this source; delete it, or re-run with `--take-source` to overwrite it");
            return recorded;
        }

        /// <summary>
        /// The author's choice of a shared skeleton survives re-extraction: a document bound to a
        /// skeleton other than one of its own model's keeps that binding, since sharing is opt-in by
        /// pointing a document at it. One nothing carries is kept too (verify reports it) unless its
        /// path is where this model's own skeleton is minted, a re-minted skeleton's stale identity.
        /// </summary>
        private MeshReferenceDocument KeepSharedSkeleton(AssetIndex index, MeshReferenceDocument existing, MeshReferenceDocument wanted)
        {
            if (existing.Skeleton is not { } chosen || chosen.Guid == wanted.Skeleton?.Guid) return wanted;

            var resolution = index.Resolve(chosen);
            if (!resolution.Found) return chosen.Path == wanted.Skeleton?.Path ? wanted : wanted with { Skeleton = chosen };
            if (MeshReferenceDocument.SlotOf(resolution.Asset) == MeshSlot.Skeleton)
            {
                try
                {
                    if (MeshReferenceStep.IsSameModel(wanted, MeshReferenceDocument.Load(fileSystem, resolution.Asset))) return wanted;
                }
                catch (Exception error) when (error is FormatException or IOException)
                {
                    // Not readable now; keep the author's binding and let verify name the fault.
                }
            }

            return wanted with { Skeleton = chosen };
        }

        /// <summary>One extracted file under the sync rule (an image today): the source side is what it extracts to now, the document side is the file on disk. <see langword="null"/> when a foreign file was refused.</summary>
        private ModelExtraction.Entry? Blob(AssetIndex index, UPath path, byte[] fresh, ModelExtraction.Entry? recorded, string kind)
        {
            var sourceSide = Fingerprint(fresh);
            var documentSide = fileSystem.FileExists(path) ? Fingerprint(fileSystem.ReadAllBytes(path)) : null;
            var relative = index.Relative(path);
            var outcome = ExtractionSync.Decide(sourceSide, documentSide, recorded?.SourceFingerprint, recorded?.DocumentFingerprint, resolution, kind);

            ModelExtraction.Entry Entry(string source, string document) => new(Reference(index, path), source, document);

            switch (outcome.Action)
            {
                case SyncAction.Create:
                    Write(index, path, fresh);
                    return Entry(sourceSide, sourceSide);

                case SyncAction.Unchanged:
                    return recorded;

                case SyncAction.TakeSource:
                    fileSystem.WriteAllBytes(path, fresh);
                    _written.Add(new ExtractedFile(relative, outcome.Note));
                    return Entry(sourceSide, sourceSide);

                case SyncAction.Adopt:
                    _kept.Add($"{relative} ({outcome.Note})");
                    return Entry(sourceSide, sourceSide);

                case SyncAction.AdoptAsIs:
                    _kept.Add($"{relative} ({outcome.Note})");
                    return Entry(sourceSide, documentSide!);

                case SyncAction.TakeDocument:
                    // The source is never written, so the record keeps its LAST-SYNCED pair: the
                    // divergence stays visible and a later re-export is the conflict it is, not a
                    // silent overwrite.
                    _warnings.Add($"{relative} changed since it was extracted, and {sourcePath.GetName()} still holds the {kind} it was extracted from; `extract --take-source` re-extracts it, or keep the edit and this warning");
                    return recorded;

                case SyncAction.ResolveToDocument:
                    // The author settled a conflict. Both sides are recorded as they stand — the
                    // source still holds its own — so the conflict is over rather than raised again
                    // on every later run.
                    _written.Add(new ExtractedFile(relative, outcome.Note));
                    return Entry(sourceSide, documentSide!);

                default:
                    _errors.Add($"{relative}: {outcome.Problem}");
                    return recorded;
            }
        }

        /// <summary>
        /// A material document per glTF material, its texture bindings resolved to identities: an
        /// embedded image through the file the record says it became, an external one through the
        /// identity the sidecar records for its slot, else the uri it spells.
        /// </summary>
        private List<ModelExtraction.NamedEntry> Materials(AssetIndex index, UPath directory, string stem, byte[] bytes, GltfAsset asset, ModelExtraction recorded, IReadOnlyList<ModelExtraction.NamedEntry> images)
        {
            var relativeSource = index.Relative(sourcePath);
            var references = GlbImportSettings.BySlot(MeshReferences.Recorded(fileSystem, sourcePath));
            var imagePaths = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var named in MeshContainer.ReadGlb(bytes))
            {
                imagePaths[named.Slot] = references.TryGetValue(named.Slot, out var entry) && MeshContainer.SameUri(entry.Uri, named.Uri) && index.Resolve(entry.Reference) is { Found: true } resolution
                    ? resolution.Path
                    : MeshContainer.AssetPathFor(relativeSource, named.Uri);
            }

            foreach (var image in images)
            {
                imagePaths[ImageSlot(image.Index)] = index.Resolve(image.Entry.Reference) is { Found: true } resolution ? resolution.Path : image.Entry.Reference.Path;
            }

            foreach (var (imageIndex, path) in _dependencyImages) imagePaths[ImageSlot(imageIndex)] = path;

            AssetReference? TextureAt(int imageIndex)
            {
                if (imageIndex < 0) return null;
                if (!imagePaths.TryGetValue(ImageSlot(imageIndex), out var path) || path is null) return null;
                return index.IdentityOf(index.Root / path) is { } guid ? new AssetReference(guid, path) : null;
            }

            var names = new UniqueNames();
            var count = asset.Materials.Length;
            var minted = new string[count];
            var documents = new CanonicalTomlTable[count];
            var unresolved = new List<string>[count];
            var foldedTransforms = new List<string>[count];
            for (var i = 0; i < count; i++)
            {
                var material = asset.Materials[i];
                minted[i] = names.Mint(material.Name ?? $"material_{i}", i);
                documents[i] = MaterialDocumentFrom(material, minted[i], TextureAt, out unresolved[i], out foldedTransforms[i]);
            }

            // A name identifies a material only when it is the material's own, occurs once in the
            // model, and the record never held it twice: the mint suffixes a repeated name, so its
            // stems say nothing about which of the repeats is which.
            var stable = asset.Materials
                .Select((material, i) => material.Name is { } name
                    && minted[i] == FileSafe(name)
                    && asset.Materials.Count(other => other.Name == name) == 1
                    && !recorded.Materials.Any(entry => IsRepeatOf(entry.Name, minted[i])))
                .ToArray();
            var fingerprints = documents.Select(document => Fingerprint(CanonicalTomlWriter.WriteBytes(Expressible(document)))).ToArray();
            var pairing = PairMaterials(recorded.Materials, minted, stable, fingerprints);

            // Paired materials reserve the documents they already have before any unpaired one
            // picks a file name, so a new material can never take a paired one's document.
            var paths = new UPath?[count];
            var claimed = new HashSet<UPath>();
            for (var i = 0; i < count; i++)
            {
                if (pairing[i] is not { } previous) continue;
                var path = Target(index, previous.Reference, UPath.Empty);
                if (path == UPath.Empty) continue;
                if (claimed.Add(path))
                {
                    paths[i] = path;
                    continue;
                }

                // A record scrambled by positional pairing can name one document for two
                // materials; the later one gets its own rather than a duplicate guid.
                _warnings.Add($"{index.Relative(path)}: the record names it for two materials; '{minted[i]}' gets a document of its own");
                pairing[i] = null;
            }

            var result = new List<(int, string, ModelExtraction.Entry?)>();
            for (var i = 0; i < count; i++)
            {
                var path = paths[i] ?? FreeMaterialPath(directory, stem, minted[i], claimed);
                foreach (var missing in unresolved[i]) _warnings.Add($"{index.Relative(path)}: {missing} names an image with no identity; the slot was left empty");
                foreach (var folded in foldedTransforms[i]) _warnings.Add($"{index.Relative(path)}: {folded}");
                result.Add((i, minted[i], Material(index, path, documents[i], pairing[i])));
            }

            return Named(result);
        }

        /// <summary>A document path for a material with none of its own: its stem, else the first
        /// numbered stem that no other material of this model holds.</summary>
        private static UPath FreeMaterialPath(UPath directory, string stem, string name, HashSet<UPath> claimed)
        {
            var path = directory / $"{stem}.{name}.material";
            for (var n = 1; !claimed.Add(path); n++) path = directory / $"{stem}.{name}_{n}.material";
            return path;
        }

        /// <summary>Whether <paramref name="recorded"/> is the mint's suffix for a repeat of <paramref name="name"/>.</summary>
        private static bool IsRepeatOf(string recorded, string name) =>
            recorded.Length > name.Length + 1
            && recorded.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase)
            && recorded.AsSpan(name.Length + 1).IndexOfAnyExceptInRange('0', '9') < 0;

        /// <summary>
        /// Each material the model has now, paired with the recorded entry that already stands for
        /// it: by name when that name is the material's own and unique on both sides, else by the
        /// glTF-expressible fingerprint when exactly one material and one entry share it (the DCC
        /// renamed it), else by index among what is still unpaired (renamed AND edited). Pairing
        /// by index first would rebind every document after an inserted or removed material.
        /// </summary>
        private static ModelExtraction.Entry?[] PairMaterials(IReadOnlyList<ModelExtraction.NamedEntry> recorded, string[] names, bool[] stable, string[] fingerprints)
        {
            var count = names.Length;
            var pairing = new ModelExtraction.Entry?[count];
            var unpaired = recorded.ToList();

            for (var i = 0; i < count; i++)
            {
                if (!stable[i]) continue;
                var name = names[i];
                if (unpaired.Count(entry => entry.Name == name) != 1) continue;
                var byName = unpaired.FindIndex(entry => entry.Name == name);
                pairing[i] = unpaired[byName].Entry;
                unpaired.RemoveAt(byName);
            }

            for (var i = 0; i < count; i++)
            {
                if (pairing[i] is not null) continue;
                var fingerprint = fingerprints[i];
                var materials = Enumerable.Range(0, count).Count(j => pairing[j] is null && fingerprints[j] == fingerprint);
                if (materials != 1 || unpaired.Count(entry => entry.Entry.SourceFingerprint == fingerprint) != 1) continue;
                var byFingerprint = unpaired.FindIndex(entry => entry.Entry.SourceFingerprint == fingerprint);
                pairing[i] = unpaired[byFingerprint].Entry;
                unpaired.RemoveAt(byFingerprint);
            }

            for (var i = 0; i < count; i++)
            {
                if (pairing[i] is not null) continue;
                var byIndex = unpaired.FindIndex(entry => entry.Index == i);
                if (byIndex < 0) continue;
                pairing[i] = unpaired[byIndex].Entry;
                unpaired.RemoveAt(byIndex);
            }

            return pairing;
        }

        /// <summary>
        /// A material under the sync rule, both ways: the source side is the document the source would
        /// extract to now, the document side is the file — both fingerprinted over the
        /// glTF-expressible subset, so a Paradise-only edit is never a divergence. An edited
        /// document stands; a re-exported material is re-extracted (keeping the document's
        /// Paradise-only fields); both changed is a conflict.
        /// </summary>
        private ModelExtraction.Entry? Material(AssetIndex index, UPath path, CanonicalTomlTable fromSource, ModelExtraction.Entry? recorded)
        {
            var relative = index.Relative(path);
            var sourceSide = Fingerprint(CanonicalTomlWriter.WriteBytes(Expressible(fromSource)));

            if (!fileSystem.FileExists(path))
            {
                Write(index, path, CanonicalTomlWriter.WriteBytes(fromSource));
                return new ModelExtraction.Entry(Reference(index, path), sourceSide, sourceSide);
            }

            CanonicalTomlTable onDisk;
            try
            {
                onDisk = MaterialDocument.Load(fileSystem, path);
            }
            catch (FormatException error)
            {
                _warnings.Add($"{relative}: {error.Message}; left alone");
                return recorded ?? new ModelExtraction.Entry(Reference(index, path), sourceSide, "");
            }

            // Both sides are fingerprinted over the glTF-expressible subset, so a Paradise-only
            // edit is never a divergence.
            var documentSide = Fingerprint(CanonicalTomlWriter.WriteBytes(Expressible(onDisk)));
            var outcome = ExtractionSync.Decide(sourceSide, documentSide, recorded?.SourceFingerprint, recorded?.DocumentFingerprint, resolution, "material");
            var entry = recorded ?? new ModelExtraction.Entry(Reference(index, path), sourceSide, documentSide);

            switch (outcome.Action)
            {
                case SyncAction.Unchanged:
                    return recorded;

                case SyncAction.TakeSource:
                    return TakeSource(index, path, fromSource, onDisk, entry, sourceSide, outcome.Note!);

                case SyncAction.TakeDocument:
                    // The source is never written: both sides are recorded as they stand, so the
                    // document holds until the source's material itself changes, which re-extracts it.
                    _kept.Add($"{relative} (edited; the document stands until {sourcePath.GetName()}'s material changes)");
                    return entry with { SourceFingerprint = sourceSide, DocumentFingerprint = documentSide };

                case SyncAction.ResolveToDocument:
                    _kept.Add($"{relative} ({outcome.Note})");
                    return entry with { SourceFingerprint = sourceSide, DocumentFingerprint = documentSide };

                case SyncAction.Adopt:
                    _kept.Add($"{relative} ({outcome.Note})");
                    return new ModelExtraction.Entry(Reference(index, path), sourceSide, sourceSide);

                case SyncAction.AdoptAsIs:
                    _kept.Add($"{relative} ({outcome.Note})");
                    return new ModelExtraction.Entry(Reference(index, path), sourceSide, documentSide);

                default:
                    _errors.Add($"{relative}: {outcome.Problem}");
                    return recorded;
            }
        }

        /// <summary>The GLB's values over the document's, keeping every field glTF cannot express.</summary>
        /// <remarks>An expressible field the GLB no longer has (an extension removed, a transform back to the identity) is
        /// dropped with the rest of the GLB's side: kept, it would still describe the material, and make the written document's
        /// fingerprint differ from the one recorded for it.</remarks>
        private ModelExtraction.Entry TakeSource(AssetIndex index, UPath path, CanonicalTomlTable fromSource, CanonicalTomlTable onDisk, ModelExtraction.Entry recorded, string sourceSide, string why)
        {
            var merged = new CanonicalTomlTable();
            foreach (var (key, value) in fromSource) merged.Add(key, value);
            foreach (var (key, value) in onDisk)
            {
                if (!merged.ContainsKey(key) && !s_expressibleKeys.Contains(key)) merged.Add(key, value);
            }

            fileSystem.WriteAllBytes(path, CanonicalTomlWriter.WriteBytes(merged));
            _written.Add(new ExtractedFile(index.Relative(path), why));
            return recorded with { SourceFingerprint = sourceSide, DocumentFingerprint = sourceSide };
        }

        /// <summary>The document keys glTF can express, in the order the extractor writes them; anything else is the document's alone.</summary>
        private static readonly string[] s_expressibleKeys =
        [
            "MetallicFactor", "RoughnessFactor", "NormalScale", "OcclusionStrength", "AlphaMode", "AlphaCutoff", "DoubleSided",
            "TransmissionFactor", "BaseColorUvOffset", "BaseColorUvScale", "BaseColorUvRotation",
            "MetallicRoughnessUvOffset", "MetallicRoughnessUvScale", "MetallicRoughnessUvRotation",
            "NormalUvOffset", "NormalUvScale", "NormalUvRotation",
            "OcclusionUvOffset", "OcclusionUvScale", "OcclusionUvRotation",
            "EmissiveUvOffset", "EmissiveUvScale", "EmissiveUvRotation",
            "ClearcoatFactor", "ClearcoatRoughnessFactor", "ClearcoatNormalScale",
            "ClearcoatUvOffset", "ClearcoatUvScale", "ClearcoatUvRotation",
            "ClearcoatNormalUvOffset", "ClearcoatNormalUvScale", "ClearcoatNormalUvRotation",
            "SheenColorFactor", "SheenRoughnessFactor", "SheenUvOffset", "SheenUvScale", "SheenUvRotation",
            "AnisotropyStrength", "AnisotropyRotation", "AnisotropyUvOffset", "AnisotropyUvScale", "AnisotropyUvRotation",
            "SpecularFactor", "SpecularColorFactor", "SpecularUvOffset", "SpecularUvScale", "SpecularUvRotation",
            "Ior",
            "IridescenceFactor", "IridescenceIor", "IridescenceThicknessMinimum", "IridescenceThicknessMaximum",
            "IridescenceUvOffset", "IridescenceUvScale", "IridescenceUvRotation",
            "TransmissionUvOffset", "TransmissionUvScale", "TransmissionUvRotation",
            "DiffuseTransmissionFactor", "DiffuseTransmissionColorFactor",
            "DiffuseTransmissionUvOffset", "DiffuseTransmissionUvScale", "DiffuseTransmissionUvRotation",
            "BaseColorTexture", "MetallicRoughnessTexture", "NormalTexture", "OcclusionTexture", "EmissiveTexture",
            "ClearcoatTexture", "ClearcoatRoughnessTexture", "ClearcoatNormalTexture", "SheenColorTexture", "SheenRoughnessTexture",
            "AnisotropyTexture", "SpecularColorTexture", "SpecularTexture", "IridescenceTexture", "IridescenceThicknessTexture",
            "TransmissionTexture", "DiffuseTransmissionColorTexture", "DiffuseTransmissionTexture",
            "BaseColorFactor", "EmissiveFactor",
        ];

        /// <summary>The material restricted to what glTF can express, in a fixed order: what a fingerprint is taken over.</summary>
        private static CanonicalTomlTable Expressible(CanonicalTomlTable material)
        {
            var subset = new CanonicalTomlTable();
            foreach (var key in s_expressibleKeys)
            {
                if (material.Value(key) is { } value) subset.Add(key, value);
            }

            return subset;
        }

        private static CanonicalTomlTable MaterialDocumentFrom(GltfMaterialData material, string name, Func<int, AssetReference?> textureAt, out List<string> unresolved, out List<string> foldedTransforms)
        {
            unresolved = [];
            foldedTransforms = [];
            var table = new CanonicalTomlTable
            {
                { "Name", name },
                { "MetallicFactor", Widen(material.MetallicFactor) },
                { "RoughnessFactor", Widen(material.RoughnessFactor) },
                { "NormalScale", Widen(material.NormalScale) },
                { "OcclusionStrength", Widen(material.OcclusionStrength) },
                { "AlphaMode", material.AlphaMode.ToString() },
                { "AlphaCutoff", Widen(material.AlphaCutoff) },
                { "DoubleSided", material.DoubleSided },
                { "TransmissionFactor", Widen(material.TransmissionFactor) },
                { "BaseColorUvOffset", new List<object> { Widen(material.BaseColorUvTransform.Offset.X), Widen(material.BaseColorUvTransform.Offset.Y) } },
                { "BaseColorUvScale", new List<object> { Widen(material.BaseColorUvTransform.Scale.X), Widen(material.BaseColorUvTransform.Scale.Y) } },
                { "BaseColorUvRotation", Widen(material.BaseColorUvTransform.Rotation) },
            };

            // Written only where the source has them, so that a material without them extracts to the
            // document, and the fingerprint, it did before #571.
            AddUvTransform(table, "MetallicRoughness", material.MetallicRoughnessUvTransform);
            AddUvTransform(table, "Normal", material.NormalUvTransform);
            AddUvTransform(table, "Occlusion", material.OcclusionUvTransform);
            AddUvTransform(table, "Emissive", material.EmissiveUvTransform);
            if (material.Clearcoat is { } clearcoat)
            {
                table.Add("ClearcoatFactor", Widen(clearcoat.Factor));
                table.Add("ClearcoatRoughnessFactor", Widen(clearcoat.RoughnessFactor));
                table.Add("ClearcoatNormalScale", Widen(clearcoat.NormalScale));
            }

            if (material.Sheen is { } sheen)
            {
                table.Add("SheenColorFactor", Triple(sheen.ColorFactor));
                table.Add("SheenRoughnessFactor", Widen(sheen.RoughnessFactor));
            }

            if (material.Anisotropy is { } anisotropy)
            {
                table.Add("AnisotropyStrength", Widen(anisotropy.Strength));
                table.Add("AnisotropyRotation", Widen(anisotropy.Rotation));
            }

            if (material.Specular is { } specular)
            {
                table.Add("SpecularFactor", Widen(specular.Factor));
                table.Add("SpecularColorFactor", Triple(specular.ColorFactor));
            }

            if (material.Ior is { } ior) table.Add("Ior", Widen(ior));
            if (material.Iridescence is { } iridescence)
            {
                table.Add("IridescenceFactor", Widen(iridescence.Factor));
                table.Add("IridescenceIor", Widen(iridescence.Ior));
                table.Add("IridescenceThicknessMinimum", Widen(iridescence.ThicknessMinimum));
                table.Add("IridescenceThicknessMaximum", Widen(iridescence.ThicknessMaximum));
            }

            AddPackedUvTransform(table, "Clearcoat", ("ClearcoatTexture", material.Clearcoat?.Texture),
                ("ClearcoatRoughnessTexture", material.Clearcoat?.RoughnessTexture), foldedTransforms);
            AddUvTransform(table, "ClearcoatNormal", material.Clearcoat?.NormalTexture?.UvTransform ?? GltfUvTransform.Identity);
            AddPackedUvTransform(table, "Sheen", ("SheenColorTexture", material.Sheen?.ColorTexture),
                ("SheenRoughnessTexture", material.Sheen?.RoughnessTexture), foldedTransforms);
            AddUvTransform(table, "Anisotropy", material.Anisotropy?.Texture?.UvTransform ?? GltfUvTransform.Identity);
            AddPackedUvTransform(table, "Specular", ("SpecularColorTexture", material.Specular?.ColorTexture),
                ("SpecularTexture", material.Specular?.Texture), foldedTransforms);
            AddPackedUvTransform(table, "Iridescence", ("IridescenceTexture", material.Iridescence?.Texture),
                ("IridescenceThicknessTexture", material.Iridescence?.ThicknessTexture), foldedTransforms);
            AddUvTransform(table, "Transmission", material.TransmissionTexture?.UvTransform ?? GltfUvTransform.Identity);
            if (material.DiffuseTransmission is { } diffuseTransmission)
            {
                table.Add("DiffuseTransmissionFactor", Widen(diffuseTransmission.Factor));
                table.Add("DiffuseTransmissionColorFactor", Triple(diffuseTransmission.ColorFactor));
            }

            AddPackedUvTransform(table, "DiffuseTransmission", ("DiffuseTransmissionColorTexture", material.DiffuseTransmission?.ColorTexture),
                ("DiffuseTransmissionTexture", material.DiffuseTransmission?.Texture), foldedTransforms);

            foreach (var (key, image) in new[]
            {
                ("BaseColorTexture", material.BaseColorImage),
                ("MetallicRoughnessTexture", material.MetallicRoughnessImage),
                ("NormalTexture", material.NormalImage),
                ("OcclusionTexture", material.OcclusionImage),
                ("EmissiveTexture", material.EmissiveImage),
            })
            {
                var reference = textureAt(image);
                if (image >= 0 && reference is null) unresolved.Add(key);
                table.Add(key, AssetReferenceCodec.Write(reference));
            }

            // Written only where the source has them, as the extensions' factors are.
            foreach (var (key, use) in new[]
            {
                ("ClearcoatTexture", material.Clearcoat?.Texture),
                ("ClearcoatRoughnessTexture", material.Clearcoat?.RoughnessTexture),
                ("ClearcoatNormalTexture", material.Clearcoat?.NormalTexture),
                ("SheenColorTexture", material.Sheen?.ColorTexture),
                ("SheenRoughnessTexture", material.Sheen?.RoughnessTexture),
                ("AnisotropyTexture", material.Anisotropy?.Texture),
                ("SpecularColorTexture", material.Specular?.ColorTexture),
                ("SpecularTexture", material.Specular?.Texture),
                ("IridescenceTexture", material.Iridescence?.Texture),
                ("IridescenceThicknessTexture", material.Iridescence?.ThicknessTexture),
                ("TransmissionTexture", material.TransmissionTexture),
                ("DiffuseTransmissionColorTexture", material.DiffuseTransmission?.ColorTexture),
                ("DiffuseTransmissionTexture", material.DiffuseTransmission?.Texture),
            })
            {
                if (use is not { } texture) continue;
                if (textureAt(texture.Image) is { } reference) table.Add(key, AssetReferenceCodec.Write(reference));
                else unresolved.Add(key);
            }

            table.Add("BaseColorFactor", Colour(material.BaseColorFactor.X, material.BaseColorFactor.Y, material.BaseColorFactor.Z, material.BaseColorFactor.W));
            table.Add("EmissiveFactor", Colour(material.EmissiveFactor.X, material.EmissiveFactor.Y, material.EmissiveFactor.Z, 1f));
            return table;
        }

        private static void AddUvTransform(CanonicalTomlTable table, string texture, GltfUvTransform transform)
        {
            if (transform == GltfUvTransform.Identity) return;
            table.Add($"{texture}UvOffset", new List<object> { Widen(transform.Offset.X), Widen(transform.Offset.Y) });
            table.Add($"{texture}UvScale", new List<object> { Widen(transform.Scale.X), Widen(transform.Scale.Y) });
            table.Add($"{texture}UvRotation", Widen(transform.Rotation));
        }

        /// <summary>The one transform of two textures the build packs into one: the first's, or the second's where there is no first.</summary>
        private static void AddPackedUvTransform(CanonicalTomlTable table, string texture, (string Key, GltfTextureUse? Use) first,
            (string Key, GltfTextureUse? Use) second, List<string> folded)
        {
            if ((first.Use ?? second.Use) is not { } kept) return;
            AddUvTransform(table, texture, kept.UvTransform);
            if (first.Use is not null && second.Use is { } other && other.UvTransform != kept.UvTransform)
                folded.Add($"{second.Key} has a KHR_texture_transform of its own, but is packed into one texture with {first.Key} and takes its transform");
        }

        /// <summary>A linear colour as three numbers, which the document contract reads at full precision, where it reads a
        /// <see cref="Colour"/> table as an 8-bit <c>Color32</c>.</summary>
        private static List<object> Triple(Vector3 value) => [Widen(value.X), Widen(value.Y), Widen(value.Z)];

        private static CanonicalTomlTable Colour(float r, float g, float b, float a)
            => new() { { "r", Widen(r) }, { "g", Widen(g) }, { "b", Widen(b) }, { "a", Widen(a) } };

        /// <summary>A GLB float as the document's double: the float's shortest round-trip form, so <c>0.1f</c> is written <c>0.1</c> and not <c>0.10000000149011612</c>, and a hand-typed <c>0.1</c> fingerprints the same.</summary>
        private static double Widen(float value) => double.Parse(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>Writes a starter prefab for a newly extracted model, and reports whether it wrote one.</summary>
        /// <remarks>
        /// A SEED, not a projection: nothing records that this prefab came from this source, nothing
        /// updates it when the model changes, and nothing deletes it when the model goes (#256). It
        /// exists so a dropped-in model is placeable straight away; from the moment it is written it
        /// is an ordinary document its author owns.
        /// <para>
        /// Skipped when anything already references the mesh — the prefab written last time, one
        /// that was moved somewhere else since, or a hand-authored document that adopted the mesh.
        /// The question is asked of the reference graph rather than of a link recorded in the
        /// sidecar, because a query cannot go stale and covers the adopter a recorded link never
        /// knew about. Only reached when no prefab sits at the target path, so the walk is paid on
        /// first import rather than on every extract.
        /// </para>
        /// </remarks>
        private bool Seed(AssetIndex index, AssetProjectLayout layout, UPath path, string stem, ModelExtraction extraction, CookedGlb cooked)
        {
            if (fileSystem.FileExists(path))
            {
                _kept.Add(index.Relative(path));
                return false;
            }

            // Every referrer BUT the model itself: a source's sidecar names the mesh it extracted, and
            // that is the extraction record, not somebody placing it. One walk per seeded model;
            // sharing one across the verb's loop would be stale, since each extract writes
            // documents the next would have to see.
            if (extraction.Mesh is { } seeded && seeded.Guid != Guid.Empty
                && ReferenceGraph.Build(fileSystem, layout, index, importers: chain)
                    .DependentsOf(seeded.Guid)
                    .Where(edge => edge.ReferrerPath != sourcePath)
                    .ToList() is { Count: > 0 } dependents)
            {
                // Reported as kept like a prefab found at the target path: both are "a prefab for
                // this model already exists", and which of the two it is depends only on where
                // the author left the file.
                var referrer = index.Relative(dependents[0].ReferrerPath);
                _kept.Add(referrer);
                log.LogInformation(
                    "seed: no prefab for {Glb}; {Referrer} already places {Mesh}",
                    index.Relative(sourcePath), referrer, seeded.Path);
                return false;
            }

            var document = new PrefabDocument();
            var root = PrefabObject.WithMeta(Guid.NewGuid(), stem);

            var skinned = cooked.Mesh.Layout == MeshVertexLayout.Skinned;
            if (MeshComponent(layout, skinned) is { } component)
            {
                root.Components.Add(new PrefabComponent(component.Id, component.Type, new CanonicalTomlTable
                {
                    { component.Field, AssetReferenceCodec.Write(extraction.Mesh!) },
                }));
            }
            else
            {
                _warnings.Add($"{index.Relative(path)}: the game's schema names no mesh-bearing component, so the prefab carries no mesh; add one by hand");
            }

            var slots = new List<object>();
            foreach (var materialIndex in cooked.SlotMaterials)
            {
                var entry = materialIndex < 0 ? null : extraction.Materials.FirstOrDefault(m => m.Index == materialIndex)?.Entry;
                slots.Add(AssetReferenceCodec.Write(entry?.Reference));
            }

            root.Components.Add(new PrefabComponent(ModelExtraction.MaterialsComponentId, ModelExtraction.MaterialsComponentType, new CanonicalTomlTable { { "Slots", slots } }));
            document.Objects.Add(root);

            // Save writes bytes, not directories, and the prefab is the one output that can be the
            // first thing to land in its folder — every other kind goes through Write.
            fileSystem.CreateDirectory(path.GetDirectory());
            PrefabDocumentSerializer.Save(fileSystem, path, document);
            _written.Add(new ExtractedFile(index.Relative(path)));
            Minted(path);
            return true;
        }

        /// <summary>The component the game authors a mesh into: the manifest's choice, else the schema's — a component with a mesh-authored field, "Skinned" in its name deciding the rigged one.</summary>
        private (Guid Id, string Type, string Field)? MeshComponent(AssetProjectLayout layout, bool skinned)
        {
            var schemaPath = layout.Editor / "authoring-schema.json";
            if (!fileSystem.FileExists(schemaPath))
            {
                _warnings.Add("no .editor/authoring-schema.json: build the game's launcher once so the prefab can name its mesh component");
                return null;
            }

            AuthoringSchemaDocument schema;
            try
            {
                schema = AuthoringSchemaReader.Read(fileSystem.ReadAllText(schemaPath));
            }
            catch (Exception error) when (error is InvalidDataException or FormatException or System.Text.Json.JsonException)
            {
                _warnings.Add($"the authoring schema could not be read ({error.Message}); the prefab carries no mesh component");
                return null;
            }

            var candidates = schema.Components
                .SelectMany(component => component.Fields
                    .Where(field => field.AuthoredBy == AuthoredBySources.Mesh)
                    .Select(field => (component.Id, component.Type, field.Name)))
                .ToList();
            if (candidates.Count == 0) return null;

            var wanted = skinned ? _extract.SkinnedMeshComponent : _extract.StaticMeshComponent;
            if (wanted is not null)
            {
                var named = candidates.FirstOrDefault(c => string.Equals(c.Type, wanted, StringComparison.Ordinal) || c.Type.EndsWith("." + wanted, StringComparison.Ordinal));
                if (named != default) return named;
                _warnings.Add($"project.toml names mesh component '{wanted}', which the schema does not have; choosing by name instead");
            }

            return candidates.FirstOrDefault(
                c => c.Type.Contains("Skinned", StringComparison.OrdinalIgnoreCase) == skinned,
                candidates[0]);
        }

        private void Write(AssetIndex index, UPath path, byte[] bytes)
        {
            fileSystem.CreateDirectory(path.GetDirectory());
            fileSystem.WriteAllBytes(path, bytes);
            _written.Add(new ExtractedFile(index.Relative(path)));
            Minted(path);
        }

        private void Minted(UPath path)
        {
            _minted.Add(path);
        }

        /// <summary>The entries that resolved; a refused one has already been reported and is not recorded.</summary>
        private static List<ModelExtraction.NamedEntry> Named(IEnumerable<(int Index, string Name, ModelExtraction.Entry? Entry)> entries)
            => entries.Where(e => e.Entry is not null).Select(e => new ModelExtraction.NamedEntry(e.Index, e.Name, e.Entry!)).ToList();

        private static AssetReference Reference(AssetIndex index, UPath path)
            => new(index.IdentityOf(path) ?? Guid.Empty, index.Relative(path));

        private static ModelExtraction Identified(AssetIndex index, ModelExtraction extraction) => extraction with
        {
            Mesh = extraction.Mesh is null ? null : Identified(index, extraction.Mesh),
            Skeleton = extraction.Skeleton is null ? null : Identified(index, extraction.Skeleton),
            Clips = extraction.Clips.Select(clip => clip with { Reference = Identified(index, clip.Reference) }).ToList(),
            Materials = extraction.Materials.Select(material => material with { Entry = Identified(index, material.Entry) }).ToList(),
            Images = extraction.Images.Select(image => image with { Entry = Identified(index, image.Entry) }).ToList(),
        };

        private static ModelExtraction.Entry Identified(AssetIndex index, ModelExtraction.Entry entry)
            => entry with { Reference = Identified(index, entry.Reference) };

        private static AssetReference Identified(AssetIndex index, AssetReference reference)
            => Reference(index, index.Root / reference.Path);

        private static string Fingerprint(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

        // Use one file-stem policy on every platform: Windows-reserved characters plus spaces.
        // Path.GetInvalidFileNameChars alone would permit different names on Unix.
        private static readonly char[] s_unsafe = ['<', '>', ':', '"', '/', '\\', '|', '?', '*', ' '];

        private static string FileSafe(string name)
        {
            var chars = name.Select(c => s_unsafe.Contains(c) || c < ' ' ? '_' : c).ToArray();
            return new string(chars);
        }

        /// <summary>File stems for one kind within one run: glTF names are optional and need not be unique, and file-safing merges more, so a collision gets its glTF index appended.</summary>
        private sealed class UniqueNames
        {
            private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

            public string Mint(string name, int index)
            {
                var safe = FileSafe(name);
                if (safe.Length == 0) safe = $"_{index}";
                var unique = _used.Add(safe) ? safe : $"{safe}_{index}";
                _used.Add(unique);
                return unique;
            }
        }

        private ExtractResult Fail(string error)
        {
            _errors.Add(error);
            return Finish();
        }

        private bool _hasAuthoredParts;

        private ExtractResult Finish() => new(_errors.Count == 0, _errors, _written, _kept, _warnings, _hasAuthoredParts);
    }
}
