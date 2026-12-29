using Microsoft.Extensions.Logging;

using Paradise.Assets.Documents;
using Paradise.Assets.Project;

using Zio;

namespace Paradise.Assets.Pipeline;

/// <summary>Inputs, outputs and services available to an importer.</summary>
/// <remarks>
/// <paramref name="FileSystem"/> records reads and existence checks; sources are read-only,
/// case-exact and cannot be listed. The runner records other dependencies, such as tool versions
/// and profile settings, in the index environment. Verify ensures <paramref name="Meta"/> exists.
/// <paramref name="Sources"/> resolves reference GUIDs; <paramref name="Importers"/> determines
/// referenced assets' output paths through <see cref="RequireRuntimeAsset(Paradise.Authoring.AssetReference, out string?)"/>.
/// <see cref="Resolve"/> records a cook input and ships nothing; the two <c>RequireRuntimeAsset</c>
/// overloads are the only calls that make a release pack carry another asset's output.
/// </remarks>
public sealed record ImportContext(
    IFileSystem FileSystem,
    AssetIndex Sources,
    AssetProjectLayout Layout,
    IReadOnlyList<IAssetImporter> Importers,
    UPath Asset,
    string Source,
    AssetSidecar? Meta,
    BuildProfile Profile,
    ProjectOutputTarget Target,
    IFileSystem Output,
    ArtifactCache Cache,
    ITextureEncoder? Encoder,
    ILogger Log)
{
    private readonly HashSet<string> _runtimeDependencies = new(StringComparer.Ordinal);

    public UPath AssetsRoot => Sources.Root;

    internal IReadOnlyCollection<string> RuntimeDependencies => _runtimeDependencies;

    /// <summary>Declares a cooked output path that this asset needs at runtime.</summary>
    /// <remarks>
    /// Use this for runtime paths a custom format carries or companion outputs it needs; an
    /// authored reference goes through the overload taking one. Source reads and Resolve are build
    /// inputs only. Dependencies apply to every output of this import and survive incremental reuse.
    /// The path must match the cooked output's exact case, even on case-insensitive filesystems:
    /// the pack reader uses case-exact paths on every platform.
    /// </remarks>
    public void RequireRuntimeAsset(string builtPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(builtPath);
        if (builtPath.Contains('\\') || builtPath.Contains(':') || builtPath.Any(char.IsControl)
            || builtPath.StartsWith('/') || builtPath.Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("A runtime dependency must be a canonical relative cooked file path.", nameof(builtPath));
        _runtimeDependencies.Add(builtPath);
    }

    /// <summary>The build's shared cooked model, when the runner provides one; null cooks per document.</summary>
    internal CookedModelCache? CookedModels { get; init; }

    /// <summary>What the project's materials bind; null when the host supplies none.</summary>
    internal MaterialTextures? Materials { get; init; }

    /// <summary>The preset the materials binding this asset need, or null when none does; either answer is recorded as an input.</summary>
    internal TexturePreset? MaterialPreset()
    {
        if (Materials is null || Meta is null) return null;
        var preset = Materials.PresetOf(Meta.Guid);
        (FileSystem as ObservedSources)?.NoteMaterialUse(Asset, preset);
        return preset;
    }

    /// <summary>Case-insensitive, with dot.</summary>
    public bool HasExtension(params ReadOnlySpan<string> extensions)
    {
        var extension = Asset.GetExtensionWithDot() ?? string.Empty;
        foreach (var claimed in extensions)
        {
            if (string.Equals(claimed, extension, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    public bool IsManifest => Source == AssetProjectLayout.ManifestFileName;

    /// <summary>Resolves an authored reference — the guid decides — and records the dependency it creates.</summary>
    /// <remarks>
    /// The recorded input is the referenced asset's SIDECAR, not the asset. What this output
    /// depends on is WHERE that guid lives, and the sidecar beside the asset is the record of
    /// that: reading it here is what makes a rename of the referenced asset rebuild this one.
    /// Depending on the asset's own bytes instead would miss a move (the bytes are identical at
    /// the new path) and rebuild on every unrelated edit to it.
    /// </remarks>
    public ReferenceResolution Resolve(Paradise.Authoring.AssetReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);

        var resolution = Sources.Resolve(reference);
        if (!resolution.Found) return resolution;

        var sidecar = SidecarMeta.PathFor(resolution.Asset);
        if (FileSystem.FileExists(sidecar)) FileSystem.ReadAllBytes(sidecar);

        return resolution;
    }

    /// <summary>
    /// Declares that this asset needs the asset <paramref name="reference"/> names at runtime, and
    /// returns where the build writes it, assets-relative, so a built document can spell it and the
    /// runtime opens a path without knowing how the build renames things; null with
    /// <paramref name="problem"/> set when nothing will be built for it, which declares nothing.
    /// The path is the referenced asset's IMPORTER's answer (<see cref="IAssetImporter.BuiltPath"/>),
    /// through its sidecar: the importer that writes a texture as KTX2 is the one that knows it does.
    /// </summary>
    /// <remarks>
    /// Reads the referenced sidecar through the observed filesystem so identity, path and importer
    /// changes invalidate documents that depend on the resulting built path.
    /// </remarks>
    public string? RequireRuntimeAsset(Paradise.Authoring.AssetReference reference, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(reference);

        problem = null;
        var resolution = Resolve(reference);
        if (!resolution.Found)
        {
            problem = $"references '{reference.Path}' (guid {DocumentGuid.Format(reference.Guid)}), which no asset under assets/ carries";
            return null;
        }

        var meta = AssetSidecar.TryLoad(FileSystem, resolution.Asset, Importers);
        var chain = ImporterChain.For(Importers, new ImportCandidate(FileSystem, Layout, resolution.Asset, meta));
        // Verify refuses such a sidecar before a build reaches here; this is for a host that bakes
        // without verifying first, and it says the same thing verify would.
        if (chain.Unknown)
        {
            problem = $"references '{resolution.Path}', whose sidecar names importer '{chain.Name}', which this chain does not have (it has: {ImporterChain.Resolution.Known(Importers)}), so nothing will exist for it in the build tree";
            return null;
        }

        if (chain.Importer is not { } importer)
        {
            problem = $"references '{resolution.Path}', which no importer in this chain claims, so nothing will exist for it in the build tree";
            return null;
        }

        var path = importer.BuiltPath(this, resolution, out problem);
        if (path is not null) RequireRuntimeAsset(path);
        return path;
    }

    /// <summary>
    /// Resolves a path a FILE FORMAT carries — a GLB's image uri — against the real tree and
    /// records the dependency; returns the error to report, or null when it resolves.
    /// </summary>
    /// <remarks>
    /// This checks only the supplied path; it does not consult container-sidecar identities.
    /// Authored identity-bearing references use <see cref="Resolve"/> instead.
    /// </remarks>
    public string? CheckReference(string reference, out UPath resolved)
    {
        ArgumentNullException.ThrowIfNull(reference);

        resolved = (Asset.GetDirectory() / Uri.UnescapeDataString(reference)).ToAbsolute();
        var problem = Sources.Problem(resolved, reference);
        // Through the observed filesystem, so the index rebuilds this asset when the file it
        // references appears or disappears.
        FileSystem.FileExists(resolved);
        return problem is null ? null : $"{Source}: {problem}";
    }
}

/// <summary>What an importer may consult to state <see cref="IAssetImporter.CacheSignatureFor"/>.</summary>
public sealed class CacheSignatureContext
{
    private readonly AssetIndex _index;
    private readonly AssetIgnoreRules _ignore;

    internal CacheSignatureContext(AssetProjectLayout layout, AssetIndex index, AssetIgnoreRules ignore)
    {
        Layout = layout;
        _index = index;
        _ignore = ignore;
    }

    public AssetProjectLayout Layout { get; }

    /// <summary>Every file under <c>assets/</c> the build considers: scanned and not ignored, sidecars included.</summary>
    public IEnumerable<UPath> Sources => _index.Files.Where(path => !_ignore.Matches(Layout.Assets, path));
}

/// <summary>Claims assets for sidecar selection and imports those assigned to its recorded name.</summary>
/// <remarks>
/// The chain asks <see cref="Claims"/> in reverse list order when no importer is recorded.
/// A recorded importer is authoritative: an unknown name or an <see cref="Import"/> decline
/// fails the build rather than trying another importer. Validate before writing and read inputs
/// through <see cref="ImportContext.FileSystem"/> so incremental reuse tracks their changes.
/// </remarks>
public interface IAssetImporter
{
    string Name { get; }

    /// <summary>False for outputs addressed by path alone (a config).</summary>
    bool RecordsIdentity { get; }

    /// <summary>
    /// Whether this importer handles the candidate, using its path and at most its header.
    /// </summary>
    /// <remarks>The chain asks only when no importer name is recorded; tooling persists the choice in the sidecar.</remarks>
    bool Claims(ImportCandidate candidate);

    /// <summary>
    /// Imports an asset the sidecar names this importer for. A failure is reported through
    /// <paramref name="errors"/>, prefixed with the source, and writes nothing. Returning false
    /// says the asset is not what it claimed to be — kept as a guard, since a hand-edited
    /// <c>importer</c> line can name this importer for anything, and the build reports it.
    /// </summary>
    bool Import(ImportContext context, List<string> errors);

    /// <summary>
    /// Whether <see cref="Import"/> may run for several assets at once, when the build has workers
    /// (<see cref="BuildRunner.Workers"/>). False, the default, keeps this importer's assets on the build
    /// thread in source order.
    /// </summary>
    /// <remarks>Opt in only when an import touches nothing but its own <see cref="ImportContext"/>: its
    /// observed sources, its output, the artifact cache and the encoder are safe to share; static state, a
    /// shared converter run or a cache of the last model are not. Results merge in source order either way,
    /// so the build's outputs, manifest and errors do not depend on which import finishes first.</remarks>
    bool SupportsConcurrentImport => false;

    /// <summary>
    /// What shapes this importer's output besides its code and the files it reads: an external
    /// tool's version, a setting read from outside <c>assets/</c>. Empty, the default, when nothing does;
    /// null counts as empty.
    /// </summary>
    /// <remarks>The build's reuse key already holds every importer's name, type and module version,
    /// so recompiling an importer rebuilds what it built; this adds what the code cannot show.
    /// Changing it rebuilds every asset, as an engine upgrade does. Inputs read through
    /// <see cref="ImportContext.FileSystem"/> are tracked per asset and need not appear here. An
    /// output that depends on anything else, neither read through the observed filesystem nor
    /// declared here, can be reused stale.</remarks>
    string CacheSignature => "";

    /// <summary><see cref="CacheSignature"/> for one build, asked once before anything is imported.</summary>
    /// <remarks>Override when stating the signature costs something only some projects should pay,
    /// such as running an external tool to ask its version: return empty when
    /// <see cref="CacheSignatureContext.Sources"/> holds nothing the tool would shape.</remarks>
    string CacheSignatureFor(CacheSignatureContext context) => CacheSignature;

    /// <summary>
    /// Every reference <paramref name="asset"/> holds — from its bytes and from its sidecar.
    /// <see cref="AssetReferences.None"/> for a kind that holds none (the default), never null:
    /// the graph, <c>mv</c>, <c>rm</c>, <c>refs</c>, <c>verify</c> and the watcher iterate what
    /// comes back. Which importer is asked is the sidecar's to say, not this method's.
    /// </summary>
    AssetReferences References(ReferenceContext context, UPath asset) => AssetReferences.None;

    /// <summary>
    /// Brings the asset's references in line with the tree — its sidecar's entries, and its own
    /// bytes when <see cref="ReferenceContext.RewriteSources"/> allows — through the one rule: the
    /// guid decides, the path is a hint. Null when nothing changed; otherwise names the file it
    /// wrote, which for an asset whose references live in its sidecar is the sidecar. Dispatch uses
    /// the resolved importer independently of a prior <see cref="References"/> call.
    /// </summary>
    RepairedDocument? Rewrite(ReferenceContext context, UPath asset) => null;

    /// <summary>
    /// Where the build writes <paramref name="asset"/>, assets-relative, for a document that
    /// references it: the path this importer's <see cref="Import"/> writes for it. The default is
    /// the asset's own path, which is right for every importer that writes an asset at its own
    /// name (mesh, animation, audio); one that renames (a texture to KTX2, a document to the
    /// profile's extension) or builds something else in its place (a GLB, whose mesh document is
    /// what ships) says so here. Null with <paramref name="problem"/> set when nothing will be built.
    /// </summary>
    string? BuiltPath(ImportContext context, ReferenceResolution asset, out string? problem)
    {
        problem = null;
        return asset.Path;
    }

    /// <summary>The sidecar settings domains this importer reads, so <c>verify</c> knows a table under one is meant and can check its shape. A domain exists exactly when a step reads it.</summary>
    IReadOnlyList<IImportSettingsDomain> SettingsDomains => [];

    // Extraction: what a SOURCE CONTAINER turns into
    //
    // A GLB is a container, and a game's own format is another. Extraction is the same importer's
    // other half rather than a second chain, so one Claims decides both and the sidecar's recorded
    // `importer` name dispatches both — hand-edit that line and extraction follows it too.
    //
    // It is NOT called from Import, and must never be: these WRITE into assets/ and mint
    // identities, while ImportContext.FileSystem is read-only there because the build index
    // records every read to decide what to rebuild. A build that wrote its own inputs would dirty
    // the tree on every CI run and invalidate its own index mid-run. `extract` and `watch` call
    // them; `build` never does.

    /// <summary>The kinds this importer's extraction writes, which is also what says whether it extracts at all. Empty for the many importers that only build a file someone else authored.</summary>
    IReadOnlyList<ExtractKindDeclaration> ExtractKinds => [];

    /// <summary>Whether this importer reads its asset as a source container. Derived, so there is no second thing to keep in step.</summary>
    bool Extracts => ExtractKinds.Count > 0;

    /// <summary>Whether the container holds anything to write documents for at all — an empty one is not an error, just nothing to do.</summary>
    bool HasParts(IFileSystem fileSystem, UPath source) => false;

    /// <summary>Whether it holds anything only <c>extract</c> writes (materials, embedded images); the documents the watcher mints on its own are not that.</summary>
    bool HasAuthoredParts(IFileSystem fileSystem, UPath source) => false;

    /// <summary>Whether <c>extract</c> has already run for it, as the sidecar records.</summary>
    bool IsExtracted(IFileSystem fileSystem, UPath source) => false;

    /// <summary>The full verb: every part, including the ones an author owns from the moment they exist.</summary>
    ExtractResult Extract(ExtractRequest request) => ExtractResult.NothingToExtract;

    /// <summary>
    /// Only the parts that carry no author work, for the watcher: minting those on a save is the
    /// same class of action as minting a sidecar, while writing a material or a prefab under an
    /// author is not.
    /// </summary>
    ExtractResult MintReferences(ExtractRequest request) => ExtractResult.NothingToExtract;
}

public static class AssetImporters
{
    /// <summary>Lowest precedence first: the chain is walked backwards so an appended importer shadows the built-in it replaces.</summary>
    public static IReadOnlyList<IAssetImporter> All { get; } =
    [
        new ConfigImporter(),
        new MaterialImporter(),
        new PrefabImporter(),
        new AudioImporter(),
        new NavMeshImporter(),
        new GlbImporter(),
        new MeshImporter(),
        new SkinnedMeshImporter(),
        new AnimationImporter(),
        new TextureImporter(),
    ];
}
