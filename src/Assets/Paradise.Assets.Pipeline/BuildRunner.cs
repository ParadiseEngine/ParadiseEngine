using System.Reflection;
using System.Security.Cryptography;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Paradise.Assets.Documents;
using Paradise.Assets.Packing;
using Paradise.Assets.Project;
using Paradise.Jobs;

using Zio;

namespace Paradise.Assets.Pipeline;

/// <summary>The outcome of one build.</summary>
public sealed record BuildResult(bool Succeeded, IReadOnlyList<string> Errors, int AssetCount, UPath Output)
{
    public UPath? PackPath { get; init; }
}

/// <summary>The <c>build</c> verb: compiles <c>assets/</c> into a build-shaped output tree.</summary>
/// <remarks>
/// No lookup table of asset kinds on purpose: what an asset IS lives in the importers, so a
/// project can append one that shadows a built-in without this file changing (a game's host
/// passes its chain through <c>BuildHost.Run</c>, issue #208). A successful build's tree holds exactly what
/// it produced: the manifest goes first and comes back last, so a tree without one is a tree a
/// build did not finish, and whatever the build did not write is swept before the manifest
/// returns (issues #201, #202).
/// </remarks>
public sealed partial class BuildRunner
{
    private readonly IFileSystem _fileSystem;
    private readonly AssetProjectLayout _layout;
    private readonly ITextureEncoder? _encoder;
    private readonly ILogger _log;
    private readonly IReadOnlyList<IAssetImporter> _importers;
    private BuildSession? _session;

    public BuildRunner(
        IFileSystem fileSystem,
        AssetProjectLayout layout,
        ITextureEncoder? encoder,
        ILogger? logger = null,
        IReadOnlyList<IAssetImporter>? importers = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(layout);

        _fileSystem = fileSystem;
        _layout = layout;
        _encoder = encoder;
        _log = logger ?? NullLogger.Instance;
        _importers = importers ?? AssetImporters.All;
    }

    /// <summary>Workers for importers that support concurrent imports (<see cref="IAssetImporter.SupportsConcurrentImport"/>); null builds everything on the calling thread.</summary>
    /// <remarks>The pool may be shared with other work but not with another build running at the same time:
    /// a pool runs one batch at a time. The encoder must then be safe to call from several threads.
    /// Progress is still reported on the building thread, as results merge in source order.</remarks>
    public JobWorkerPool? Workers { get; init; }

    /// <summary>Builds the named profile; for null, the manifest's <c>[build] default_profile</c>, else the built-in defaults. This must NOT bless a name like <c>dev</c> itself, or the CLI can silently fall out of step with it.</summary>
    /// <remarks>Never throws for a bad tree: watch runs this in a loop, and a build that took the process down with it reports nothing (issue #203).</remarks>
    /// <param name="progress">Told as each stage starts and before each source is checked or built, on the building thread.</param>
    /// <param name="sources">A scan of the assets under the manifest's ignore rules, made since the tree last changed, so a caller that just scanned saves the build reading every sidecar again; null scans.</param>
    /// <param name="changedPaths">Absolute asset, sidecar, old and new paths since the last successful run; null performs full verification and cleanup.</param>
    public BuildResult Run(string? profileName = null, ProjectOutputTarget target = ProjectOutputTarget.Build, Action<BuildProgress>? progress = null, AssetIndex? sources = null, IReadOnlySet<UPath>? changedPaths = null)
    {
        if (sources is not null && sources.Root != _layout.Assets) throw new ArgumentException($"the index is of {sources.Root}, not {_layout.Assets}", nameof(sources));
        var output = _layout.OutputFor(target);
        var previous = _session;
        // No failed or interrupted run may authorize trusting unnotified paths next time.
        _session = null;
        try
        {
            return RunCore(profileName, target, output, progress, sources, changedPaths, previous);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SidecarMetaException)
        {
            return new BuildResult(false, [$"build aborted: {error.Message}"], 0, output);
        }
    }

    private BuildResult RunCore(string? profileName, ProjectOutputTarget target, UPath output, Action<BuildProgress>? progress, AssetIndex? scanned, IReadOnlySet<UPath>? changedPaths, BuildSession? previous)
    {
        var errors = new List<string>();

        ProjectManifest projectManifest;
        try
        {
            projectManifest = ProjectManifest.Load(_fileSystem, _layout.Manifest);
        }
        catch (ProjectManifestException failure)
        {
            return new BuildResult(false, [failure.Message], 0, output);
        }

        // A project may name the profile an unnamed build uses; without one it is the built-in defaults.
        profileName ??= projectManifest.DefaultProfile;
        BuildProfile? profile = BuildProfile.Default;
        if (profileName is not null && !projectManifest.TryGetProfile(profileName, out profile))
        {
            return new BuildResult(
                false,
                [$"project.toml declares no build profile '{profileName}' (declared: {string.Join(", ", projectManifest.Profiles.Keys.DefaultIfEmpty("none"))})"],
                0, output);
        }

        var sources = scanned ?? AssetIndex.Scan(_fileSystem, _layout.Assets, projectManifest.Ignore);
        IReadOnlyList<BuildPackRoot> packRoots;
        try
        {
            // Reject unresolved roots before tool probes, cooking or invalidating a completed tree.
            packRoots = BuildPack.ResolveRoots(profile!, sources);
        }
        catch (InvalidDataException failure)
        {
            return new BuildResult(false, [failure.Message], 0, output);
        }
        var environment = Environment(sources, projectManifest.Ignore);
        var incremental = changedPaths is not null && scanned is not null
            && previous?.IsCurrent(_fileSystem, output, environment, profileName, target) == true;
        var selected = incremental ? previous!.Select(_fileSystem, sources, output, changedPaths!) : null;
        var materials = incremental ? previous!.Materials : MaterialTextures.Scan(_fileSystem, sources);
        var index = selected is null
            ? BuildIndex.Load(_fileSystem, output, profileName, target, environment, materials)
            : previous!.Index.Continue(selected);
        var verifyPaths = selected?.SelectMany(relative => new[] { sources.Root / relative, SidecarMeta.PathFor(sources.Root / relative) }).ToHashSet();
        var findings = ProjectVerifier.Verify(
            _fileSystem, _layout, sources, _importers, progress,
            settled: path => index.InputsUnchanged(_fileSystem, sources, sources.Relative(path)), selected: verifyPaths);
        var verifyErrors = findings.Where(finding => finding.Severity == VerifySeverity.Error).ToList();
        if (verifyErrors.Count > 0)
        {
            return new BuildResult(
                false,
                verifyErrors.Select(finding => finding.ToString()).ToList(),
                0, output);
        }

        var cache = ArtifactCache.ForProject(_fileSystem, _layout, _log);
        var manifest = new BuildManifest { Project = projectManifest.Name, Profile = profileName ?? "" };
        if (!_fileSystem.DirectoryExists(output)) _fileSystem.CreateDirectory(output);

        // From here until Save the tree is in flux, and a manifest describing the previous one
        // would be believed by whoever reads it (#202).
        if (_fileSystem.FileExists(output / BuildManifest.FileName)) _fileSystem.DeleteFile(output / BuildManifest.FileName);

        var folded = incremental ? previous!.FoldsCase : FoldsCase(output);
        var owners = new Dictionary<string, string>(folded ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in index.Entries.Values)
        {
            Claim(owners, entry.Assets, errors);
            manifest.Assets.AddRange(entry.Assets);
        }
        var models = new CookedModelCache();

        // Counted before the walk so the total a progress report gives is the one it finishes at.
        // The manifest is the built tree's identity database; copying sidecars was a second copy
        // of the same facts.
        var buildable = (selected is null ? sources.Files : selected.Select(relative => sources.Root / relative).Where(sources.Contains))
            .Where(path => !SidecarMeta.IsSidecarPath(path) && !projectManifest.Ignore.Matches(_layout.Assets, path))
            .OrderBy(path => path.FullName, StringComparer.Ordinal)
            .ToList();
        var prepared = Workers is { } workers
            ? ImportConcurrently(workers, buildable, sources, materials, index, output, profile!, target, cache, projectManifest.Name)
            : null;
        for (var done = 0; done < buildable.Count; done++)
        {
            var path = buildable[done];
            var relative = sources.Relative(path);
            progress?.Invoke(new BuildProgress(BuildStage.Assets, done, buildable.Count, relative));
            try
            {
                if (prepared?[done] is { } import)
                {
                    MergePrepared(import, relative, owners, manifest, index, errors);
                    continue;
                }

                if (index.TryReuse(_fileSystem, sources, relative, output, out var already))
                {
                    Claim(owners, already, errors);
                    manifest.Assets.AddRange(already);
                    continue;
                }

                var produced = manifest.Assets.Count;
                var before = errors.Count;
                var (inputs, dependencies) = Offer(path, relative, profile!, target, cache, models, output, manifest, sources, materials, errors);
                var written = manifest.Assets[produced..];
                Claim(owners, written, errors);

                if (errors.Count == before)
                {
                    index.Record(relative, inputs, written, dependencies);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Watch runs this loop unattended; an importer that throws must cost one asset,
                // not the process — and must say which asset (#203).
                errors.Add($"{relative}: {error.GetType().Name}: {error.Message}");
            }
        }

        if (errors.Count > 0) return new BuildResult(false, errors, manifest.Assets.Count, output);

        if (profile!.Pack && owners.Keys.Any(path =>
            string.Equals(path.Split('/')[0], AssetPackWriter.FileName, StringComparison.OrdinalIgnoreCase)))
            return new BuildResult(false, ["assets.pak is reserved for packed build output."], manifest.Assets.Count, output);

        progress?.Invoke(new BuildProgress(BuildStage.Finish, 0, 0, null));
        List<UPath> recoveryFiles = [];
        if (selected is null)
        {
            Respell(output, owners.Keys, folded);
            recoveryFiles = Sweep(output, owners.Keys, folded, profile.Pack);
        }
        else
        {
            Respell(output, manifest.Assets.Where(asset => selected.Contains(asset.Source)).Select(asset => asset.Path), folded);
            RemoveObsolete(output, index.PreviousOutputs(selected), owners.Keys, folded);
        }

        // An index saved beside a half-failed tree would be trusted by the next run (#202).
        index.Save(_fileSystem, output);

        BuildPackStamp? pack = null;
        try
        {
            string document = manifest.Serialize();
            if (profile.Pack)
            {
                var release = BuildPack.Select(manifest, profile, packRoots, index);
                pack = BuildPack.Publish(_fileSystem, output, release, release.Serialize(), previous?.Pack);
            }
            BuildOutput.Publish(_fileSystem, output / BuildManifest.FileName,
                stream => stream.Write(System.Text.Encoding.UTF8.GetBytes(document)));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Duplicate identities, encoding failures and failed publication are build errors.
            // The completion manifest stays absent until every release artifact succeeds.
            return new BuildResult(false, [$"build publication: {error.Message}"], manifest.Assets.Count, output);
        }

        foreach (var recovery in recoveryFiles) BuildOutput.TryDelete(_fileSystem, recovery);

        var session = incremental ? previous! : new BuildSession
        {
            Index = index,
            Materials = materials,
            Environment = environment,
            Profile = profileName,
            Target = target,
            FoldsCase = folded,
        };
        session.Commit(_fileSystem, sources, output, index, selected);
        session.Pack = pack;
        _session = session;

        return new BuildResult(true, [], manifest.Assets.Count, output)
        {
            PackPath = profile.Pack ? output / AssetPackWriter.FileName : (UPath?)null,
        };
    }

    /// <summary>
    /// What shapes output without being read from <c>assets/</c> by an importer: the encoder, the
    /// manifest (its profile table reaches every importer as <see cref="BuildProfile"/>), and this
    /// pipeline's own version. The importers' code decides what a built file is named and holds,
    /// so an engine upgrade rebuilds everything once rather than replaying outputs an unchanged
    /// asset produced under the previous rules beside ones its neighbours produced under the new.
    /// Importer types, module identities and declared <see cref="IAssetImporter.CacheSignatureFor"/>s
    /// join the key in chain order: whatever else shapes an importer's output, such as the Blender
    /// that converts a model source on the host, is that importer's to declare.
    /// </summary>
    private string Environment(AssetIndex sources, AssetIgnoreRules ignore)
    {
        var manifest = Convert.ToHexStringLower(SHA256.HashData(_fileSystem.ReadAllBytes(_layout.Manifest)));
        // The signature is free text, so it is hashed: a ';' or ':' in it cannot make two chains spell one key.
        var context = new CacheSignatureContext(_layout, sources, ignore);
        var importers = string.Join(";", _importers.Select(importer =>
            $"{importer.Name}:{importer.GetType().FullName}:{importer.GetType().Module.ModuleVersionId}:{SignatureHash(importer.CacheSignatureFor(context))}"));
        return $"pipeline={PipelineVersion};encoder={_encoder?.Identity ?? ""};manifest={manifest};importers={importers}";
    }

    /// <summary>Hex SHA-256 of a declared signature; empty for none, so a chain that declares none keeps a short key.</summary>
    private static string SignatureHash(string? signature) =>
        string.IsNullOrEmpty(signature) ? "" : Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signature)));

    private static readonly string PipelineVersion =
        typeof(BuildRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(BuildRunner).Assembly.GetName().Version?.ToString()
        ?? "";

    /// <summary>An asset settled before the in-order loop: reused from the last build, or imported by a worker.</summary>
    private sealed record PreparedImport(
        IReadOnlyList<BuiltAsset> Produced,
        IReadOnlyList<string> Errors,
        IReadOnlyList<BuildInput>? Inputs,
        IReadOnlyCollection<string>? RuntimeDependencies,
        bool Reused);

    /// <summary>Decides reuse for every asset in source order, then imports the rest whose importer supports
    /// it on <paramref name="workers"/>. Returns one entry per buildable asset, null where the in-order loop
    /// must import it itself.</summary>
    /// <remarks>Reuse is decided first and in order because it updates the index; an import never writes a
    /// source, so deciding reuse before other assets import changes no decision.</remarks>
    private PreparedImport?[] ImportConcurrently(
        JobWorkerPool workers, List<UPath> buildable, AssetIndex sources, MaterialTextures materials, BuildIndex index, UPath output,
        BuildProfile profile, ProjectOutputTarget target, ArtifactCache cache, string project)
    {
        var prepared = new PreparedImport?[buildable.Count];
        var concurrent = new List<int>();
        for (var i = 0; i < buildable.Count; i++)
        {
            var relative = sources.Relative(buildable[i]);
            try
            {
                if (index.TryReuse(_fileSystem, sources, relative, output, out var already))
                {
                    prepared[i] = new PreparedImport(already, [], null, null, Reused: true);
                    continue;
                }

                var meta = AssetSidecar.TryLoad(_fileSystem, buildable[i], _importers);
                var resolution = ImporterChain.For(_importers, new ImportCandidate(_fileSystem, _layout, buildable[i], meta));
                if (!resolution.Unknown && resolution.Importer is { SupportsConcurrentImport: true }) concurrent.Add(i);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Left to the in-order loop, which reports it against this asset.
            }
        }

        workers.For(concurrent.Count, k =>
        {
            var i = concurrent[k];
            var relative = sources.Relative(buildable[i]);
            var fragment = new BuildManifest { Project = project, Profile = "" };
            var errors = new List<string>();
            try
            {
                // A private model cache: concurrent importers do not cook models, and the shared one holds a single entry.
                var (inputs, dependencies) = Offer(buildable[i], relative, profile, target, cache, new CookedModelCache(), output, fragment, sources, materials, errors);
                prepared[i] = new PreparedImport(fragment.Assets, errors, inputs, dependencies, Reused: false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                prepared[i] = new PreparedImport([], [$"{relative}: {error.GetType().Name}: {error.Message}"], null, null, Reused: false);
            }
        });
        return prepared;
    }

    /// <summary>Folds a prepared asset into the build exactly as the in-order loop would have.</summary>
    private static void MergePrepared(PreparedImport import, string relative, Dictionary<string, string> owners, BuildManifest manifest, BuildIndex index, List<string> errors)
    {
        if (import.Reused)
        {
            Claim(owners, import.Produced, errors);
            manifest.Assets.AddRange(import.Produced);
            return;
        }

        var before = errors.Count;
        errors.AddRange(import.Errors);
        manifest.Assets.AddRange(import.Produced);
        Claim(owners, import.Produced, errors);
        if (errors.Count == before && import.Inputs is { } inputs)
        {
            index.Record(relative, inputs, import.Produced, import.RuntimeDependencies);
        }
    }

    private (IReadOnlyList<BuildInput> Inputs, IReadOnlyCollection<string> RuntimeDependencies) Offer(
        UPath path,
        string relative,
        BuildProfile profile,
        ProjectOutputTarget target,
        ArtifactCache cache,
        CookedModelCache models,
        UPath output,
        BuildManifest manifest,
        AssetIndex sources,
        MaterialTextures materials,
        List<string> errors)
    {
        using var observed = new ObservedSources(_fileSystem, sources);
        var meta = AssetSidecar.Load(observed, path, _importers);

        using var written = new RecordingFileSystem(_fileSystem, output, protectBuildMetadata: profile.Pack);
        var context = new ImportContext(
            observed, sources, _layout, _importers, path, relative, meta,
            profile, target, written, cache, _encoder, _log)
        {
            CookedModels = models,
            Materials = materials,
        };

        // The importer the sidecar names, not a search: recording it is what lets an author pick
        // one per asset, and what keeps a build from re-deciding under them. A name the chain
        // lacks, or a named importer that declines, is loud — a silent skip would ship a tree
        // missing the asset while the build reports success.
        var resolution = ImporterChain.For(_importers, new ImportCandidate(observed, _layout, path, meta));
        if (resolution.Unknown)
        {
            errors.Add($"{relative}: its sidecar names importer '{resolution.Name}', which this chain does not have (it has: {ImporterChain.Resolution.Known(_importers)})");
            return (observed.Records, []);
        }

        if (resolution.Importer is not { } handler) return (observed.Records, []);

        if (!handler.Import(context, errors))
        {
            if (resolution.Recorded) errors.Add($"{relative}: its sidecar names importer '{handler.Name}', which declined it — edit the importer line, or let `paradise assets verify --fix` re-record it after deleting the line");
            return (observed.Records, []);
        }

        foreach (var file in written.Written)
        {
            var bytes = written.ReadAllBytes(file);
            manifest.Assets.Add(new BuiltAsset
            {
                Path = file.FullName[1..],
                Source = context.Source,
                Guid = handler.RecordsIdentity && meta is { } identified && IsPrimaryOutput(file.FullName[1..], context.Source)
                    ? DocumentGuid.Format(identified.Guid)
                    : null,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                Size = bytes.Length,
            });
        }

        return (observed.Records, context.RuntimeDependencies);
    }

    /// <summary>The source's identity goes on the output that IS the source in built form — same place, same stem, whatever the extension became — and on nothing else it wrote: a mesh's externalised textures under the mesh's guid would make <c>byGuid</c> resolve the mesh to a texture.</summary>
    private static bool IsPrimaryOutput(string output, string source)
        => string.Equals(Path.ChangeExtension(output, null), Path.ChangeExtension(source, null), StringComparison.Ordinal);

    /// <summary>Two sources landing on one output path is last-writer-wins and a manifest with two entries for one file (#202).</summary>
    private static void Claim(Dictionary<string, string> owners, IReadOnlyList<BuiltAsset> assets, List<string> errors)
    {
        foreach (var asset in assets)
        {
            if (owners.TryGetValue(asset.Path, out var other) && other != asset.Source)
            {
                errors.Add($"{asset.Source}: builds to '{asset.Path}', which '{other}' also builds to; one of them must be renamed");
                continue;
            }

            owners[asset.Path] = asset.Source;
        }
    }

    /// <summary>
    /// Whether this filesystem reads two spellings of one name as one path. Probed rather than
    /// assumed, because it is a property of the MOUNT and not of the OS: macOS and Windows fold by
    /// default and can be told not to, Linux does not and can be told to. A tree that cannot be
    /// probed is reported as folding, which at worst leaves the sweep a file it could have taken;
    /// the opposite mistake deletes what the build just wrote.
    /// </summary>
    private bool FoldsCase(UPath output)
    {
        var probe = output / $"case-probe.{Guid.NewGuid():N}";
        try
        {
            _fileSystem.CreateFile(probe).Dispose();
            try
            {
                return _fileSystem.FileExists(output / probe.GetName().ToUpperInvariant());
            }
            finally
            {
                _fileSystem.DeleteFile(probe);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Deliberately every failure, not the IO family: this is a question with a safe answer,
            // and Run promises never to throw for a bad tree because watch runs it in a loop
            // (#203). Folding is that safe answer — it only ever leaves the sweep a file it could
            // have taken, where the opposite deletes what the build just wrote.
            LogCaseProbeFailed(_log, error.Message);
            return true;
        }
    }

    /// <summary>Renames what the tree misspells into what the build produced, so the manifest names paths the tree actually has.</summary>
    /// <remarks>
    /// A case-only rename under <c>assets/</c> (<c>Models/</c> → <c>models/</c>) cannot be carried
    /// by writing: where the filesystem folds case, creating <c>models/</c> beside an existing
    /// <c>Models/</c> is a no-op, so every output lands under the OLD spelling while the manifest
    /// records the new one — and <see cref="Sweep"/> then deletes those files, because what is on
    /// disk is not among the paths the build says it produced.
    /// <para>
    /// Renaming is one move, not a shuffle through a temporary name: <c>rename(2)</c> changes an
    /// entry's case in place, and Zio reaches it through the STATIC <c>Directory.Move</c>, which
    /// is the overload whose case-variation check was fixed (dotnet/runtime#30479 — the instance
    /// <c>DirectoryInfo.MoveTo</c> still refuses, #63287). Where the move is refused anyway,
    /// nothing has moved: the tree keeps the old spelling, which <see cref="Sweep"/> is separately
    /// careful not to delete, so a failure here costs a warning rather than the tree.
    /// </para>
    /// </remarks>
    private void Respell(UPath output, IEnumerable<string> produced, bool folded)
    {
        if (!folded) return;

        // By directory, so each is READ once rather than once per file in it. Order does not
        // matter, though it looks as if it should: this runs only where the filesystem folds case,
        // and there every spelling reaches the same entry, so a child renames through its parent's
        // new spelling while the parent is still stored under the old one.
        foreach (var group in Ancestry(produced).GroupBy(path => path.GetDirectory()))
        {
            var spellings = Spellings(Under(output, group.Key));
            foreach (var path in group)
            {
                var name = path.GetName();
                if (!spellings.TryGetValue(name, out var actual) || string.Equals(actual, name, StringComparison.Ordinal)) continue;

                var wanted = Under(output, path);
                var misspelled = wanted.GetDirectory() / actual;
                try
                {
                    if (_fileSystem.DirectoryExists(misspelled)) _fileSystem.MoveDirectory(misspelled, wanted);
                    else _fileSystem.MoveFile(misspelled, wanted);

                    LogRespelled(_log, actual, path.FullName[1..]);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    LogRespellFailed(_log, path.FullName[1..], error.Message);
                }
            }
        }
    }

    /// <summary>What the tree actually calls each entry directly under <paramref name="directory"/>, looked up by any spelling of the name.</summary>
    private Dictionary<string, string> Spellings(UPath directory)
    {
        var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!_fileSystem.DirectoryExists(directory)) return spellings;

        foreach (var entry in _fileSystem.EnumeratePaths(directory))
        {
            spellings[entry.GetName()] = entry.GetName();
        }

        return spellings;
    }

    /// <summary>A produced path, which <see cref="Ancestry"/> roots for the walk, back under the build tree.</summary>
    private static UPath Under(UPath output, UPath rooted)
        => rooted == UPath.Root ? output : output / rooted.FullName[1..];

    /// <summary>Every produced path and every directory above one, rooted so the walk has somewhere to stop.</summary>
    private static HashSet<UPath> Ancestry(IEnumerable<string> produced)
    {
        var paths = new HashSet<UPath>();
        foreach (var produce in produced)
        {
            for (var walk = UPath.Root / produce; walk != UPath.Root; walk = walk.GetDirectory())
            {
                paths.Add(walk);
            }
        }

        return paths;
    }

    private void RemoveObsolete(UPath output, IEnumerable<BuiltAsset> previous, IEnumerable<string> produced, bool folded)
    {
        var keep = new HashSet<string>(produced, folded ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            BuildIndex.FileName, BuildManifest.FileName,
        };
        var directories = new HashSet<UPath>();
        foreach (var asset in previous)
        {
            if (keep.Contains(asset.Path)) continue;
            var path = output / asset.Path;
            if (_fileSystem.FileExists(path)) _fileSystem.DeleteFile(path);
            for (var directory = path.GetDirectory(); directory != output && directory.IsInDirectory(output, recursive: true); directory = directory.GetDirectory())
            {
                directories.Add(directory);
            }
        }

        foreach (var directory in directories.OrderByDescending(path => path.FullName.Length))
        {
            if (_fileSystem.DirectoryExists(directory) && !_fileSystem.EnumeratePaths(directory).Any())
            {
                _fileSystem.DeleteDirectory(directory, isRecursive: false);
            }
        }
    }

    /// <summary>Removes what this build did not produce: outputs of deleted sources, outputs under a retired naming policy, partial files from a killed build (#201).</summary>
    private List<UPath> Sweep(UPath output, IEnumerable<string> produced, bool folded, bool keepPack)
    {
        // Compared the way the FILESYSTEM compares. Where it folds case, a path differing from a
        // produced one only in spelling is that same file, and taking it would delete an output of
        // this build. Respell has normally already put the spelling right; this is what keeps a
        // respell that could not run from costing the tree anyway.
        var comparer = folded ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var keep = new HashSet<string>(produced, comparer) { BuildIndex.FileName, BuildManifest.FileName };
        if (keepPack) keep.Add(AssetPackWriter.FileName);
        var recoveryFiles = new List<UPath>();

        foreach (var file in _fileSystem.EnumerateFiles(output, "*", SearchOption.AllDirectories).ToList())
        {
            var relative = file.FullName[(output.FullName.Length + 1)..];
            if (keep.Contains(relative)) continue;
            if (keepPack && file.GetDirectory() == output
                && relative.StartsWith($".{AssetPackWriter.FileName}.", StringComparison.Ordinal)
                && relative.EndsWith(".partial", StringComparison.Ordinal))
            {
                // Failed promotion/rollback may have left the only complete pack here.
                recoveryFiles.Add(file);
                continue;
            }

            try
            {
                _fileSystem.DeleteFile(file);
                LogSwept(_log, relative);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LogSweepFailed(_log, relative, error.Message);
            }
        }

        foreach (var directory in _fileSystem.EnumerateDirectories(output, "*", SearchOption.AllDirectories)
            .OrderByDescending(d => d.FullName.Length)
            .ToList())
        {
            try
            {
                if (!_fileSystem.EnumeratePaths(directory).Any()) _fileSystem.DeleteDirectory(directory, isRecursive: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }

        return recoveryFiles;
    }

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "swept: {Relative}")]
    private static partial void LogSwept(ILogger logger, string relative);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "could not sweep stale output '{Relative}' ({Reason})")]
    private static partial void LogSweepFailed(ILogger logger, string relative, string reason);

    [LoggerMessage(EventId = 12, Level = LogLevel.Information, Message = "respelled: {Actual} -> {Relative}")]
    private static partial void LogRespelled(ILogger logger, string actual, string relative);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "could not respell '{Relative}' ({Reason})")]
    private static partial void LogRespellFailed(ILogger logger, string relative, string reason);

    [LoggerMessage(EventId = 14, Level = LogLevel.Warning, Message = "could not probe the build tree for case folding, assuming it folds ({Reason})")]
    private static partial void LogCaseProbeFailed(ILogger logger, string reason);
}
