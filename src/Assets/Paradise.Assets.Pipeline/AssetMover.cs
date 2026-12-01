using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Paradise.Assets.Documents;
using Paradise.Assets.Project;
using Paradise.Authoring;

using Zio;

namespace Paradise.Assets.Pipeline;

/// <summary>What one <c>mv</c> did: the files that moved, the files rewritten to follow them (a model source's sidecar, never the model), and what it could not follow.</summary>
public sealed record MoveResult(
    bool Succeeded,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Moved,
    IReadOnlyList<string> Rewritten,
    IReadOnlyList<string> Warnings);

/// <summary>
/// The <c>mv</c> verb: moves a file or a directory under <c>assets/</c> with its sidecars and converted GLBs, then
/// follows affected references through each asset's importer. Identity never
/// changes — the sidecar travels as-is — so a reference's guid still names the same asset and
/// only its path half is touched. A rename outside this verb is not fatal — the guid still
/// resolves it and <c>verify</c> warns until <c>verify --fix</c> catches the path up — but this
/// is the tidy path: the documents follow the file in the same change (issue #208).
/// </summary>
/// <remarks>
/// A model's recorded external-file paths follow too, while its URIs stay untouched; the sidecar records their
/// identities; a uri with no identity recorded has nothing to follow it by, so one this move
/// broke is reported for `verify --fix` to record (or the mesh to be re-exported) before verify
/// says the same thing with less context.
/// </remarks>
public static partial class AssetMover
{
    public static MoveResult Move(
        IFileSystem fileSystem, AssetProjectLayout layout, UPath from, UPath to, ILogger? logger = null, IReadOnlyList<IAssetImporter>? importers = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(layout);
        from.AssertAbsolute(nameof(from));
        to.AssertAbsolute(nameof(to));

        if (Problem(fileSystem, layout, ref from, ref to) is { } problem)
        {
            return new MoveResult(false, [problem], [], [], []);
        }

        var isDirectory = fileSystem.DirectoryExists(from);
        var before = AssetIndex.Scan(fileSystem, layout.Assets);
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in before.Files)
        {
            if (SidecarMeta.IsSidecarPath(file)) continue;
            if (isDirectory ? file.IsInDirectory(from, recursive: true) : file == from)
            {
                var destination = isDirectory ? to / file.FullName[(from.FullName.Length + 1)..] : to;
                mapping[before.Relative(file)] = before.Relative(destination);
            }
        }

        var moved = new List<string>();
        var errors = new List<string>();
        try
        {
            var parent = to.GetDirectory();
            if (!fileSystem.DirectoryExists(parent)) fileSystem.CreateDirectory(parent);

            if (isDirectory)
            {
                Rename(from, to, fileSystem.MoveDirectory);
                moved.AddRange(mapping.Values);
            }
            else
            {
                var sidecar = SidecarMeta.PathFor(from);
                var hasSidecar = fileSystem.FileExists(sidecar);
                Rename(from, to, fileSystem.MoveFile);
                if (hasSidecar && MoveSidecarOrRollBack(fileSystem, before, from, to) is { } stranded)
                {
                    moved.AddRange(mapping.Values);
                    errors.Add(stranded);
                    return new MoveResult(false, errors, moved, [], []);
                }

                moved.AddRange(mapping.Values);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // What did move is reported as moved: the caller must know the tree changed.
            errors.Add($"could not move '{before.Relative(from)}' to '{before.Relative(to)}': {error.Message}");
            return new MoveResult(false, errors, moved, [], []);
        }

        var log = logger ?? NullLogger.Instance;
        foreach (var (source, destination) in mapping) LogMoved(log, source, destination);

        var warnings = new List<string>();
        try
        {
            MoveConverted(fileSystem, layout, from, to, isDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"the GLB converted from '{before.Relative(from)}' could not follow it ({error.Message}); it is converted again on the next read");
        }

        var after = AssetIndex.Scan(fileSystem, layout.Assets);
        var ignore = IgnoreRules(fileSystem, layout);
        var chain = importers ?? AssetImporters.All;
        var graph = ReferenceGraph.Build(fileSystem, layout, after, ignore, chain);
        var context = new ReferenceContext(fileSystem, layout, after, ignore);
        var rewritten = new List<string>();
        var destinations = mapping.Values.ToHashSet(StringComparer.Ordinal);

        // Only what points at something that moved, plus the moved assets themselves — a mesh's
        // unrecorded uris are relative to it, so moving it changes what every one of them names —
        // plus what the graph could not read (a document with no sidecar yet still references
        // things) and whatever holds a path-only site, which only its importer can judge.
        // Everything else is left byte for byte alone.
        var affected = new List<UPath>();
        foreach (var destination in mapping.Values)
        {
            var path = after.Root / destination;
            affected.Add(path);
            if (after.IdentityOf(path) is { } guid) affected.AddRange(graph.DependentFilesOf(guid));
        }

        affected.AddRange(graph.Unreadable);
        // A path-only holder only when THIS move touched it — it moved, or its target did. The
        // rest are `verify --fix`'s to record; recording them here dirtied every unrecorded mesh
        // on an unrelated move (review of #244).
        foreach (var (asset, site) in graph.PathOnly)
        {
            var relative = after.Relative(asset);
            if (destinations.Contains(relative) || (site.Hint is { } hint && mapping.ContainsKey(hint)))
            {
                affected.Add(asset);
            }
        }

        foreach (var path in affected.Distinct())
        {
            try
            {
                if (ReferenceChain.Rewrite(chain, context, path) is { } repaired)
                {
                    rewritten.Add(after.Relative(repaired.Path));
                    LogRewrote(log, after.Relative(repaired.Path));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The files have moved; a document this could not follow is an error the author
                // fixes by hand, not a reason to leave the rest unrewritten.
                errors.Add($"{after.Relative(path)}: could not be rewritten to follow the move ({error.Message}); its references still name the old path");
            }
        }

        // A path-only site this move broke — the target moved away, or the holder moved away from
        // it — has nothing to follow it by; one already broken belongs to verify.
        foreach (var (asset, site) in graph.PathOnly)
        {
            var relative = after.Relative(asset);
            var holderMoved = destinations.Contains(relative);
            var stillThere = site.Hint is { } hint && after.Contains(after.Root / hint);
            if (stillThere) continue;
            if (!holderMoved && !(site.Hint is { } hinted && mapping.ContainsKey(hinted))) continue;

            warnings.Add(
                $"{relative}: references '{site.Spelled}' in {site.Where} with no identity recorded, so the move could not " +
                "follow it — run `paradise assets verify --fix` to record the references, then move again, or re-export it");
        }

        warnings.AddRange(StrandedDependencies(fileSystem, layout, mapping));
        return new MoveResult(errors.Count == 0, errors, moved, rewritten, warnings);
    }

    /// <summary>Moves the sidecar after its asset, or puts the asset back when the sidecar cannot follow.</summary>
    /// <remarks>
    /// An asset apart from its sidecar has lost its identity: a build would mint it a new guid and every reference
    /// would dangle. When the sidecar fails, the asset moves back and the failure is rethrown, so nothing moved.
    /// </remarks>
    /// <returns>Null when the sidecar followed; otherwise, when the asset could not move back either, the error saying where each now is.</returns>
    private static string? MoveSidecarOrRollBack(IFileSystem fileSystem, AssetIndex before, UPath from, UPath to)
    {
        var sidecar = SidecarMeta.PathFor(from);
        try
        {
            Rename(sidecar, SidecarMeta.PathFor(to), fileSystem.MoveFile);
            return null;
        }
        catch (Exception sidecarError) when (sidecarError is IOException or UnauthorizedAccessException)
        {
            try
            {
                Rename(to, from, fileSystem.MoveFile);
            }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
            {
                return $"'{before.Relative(to)}' moved but its sidecar could not follow ({sidecarError.Message}), and moving it back failed " +
                    $"({restoreError.Message}); move '{before.Relative(sidecar)}' beside it by hand, or the asset loses its identity";
            }

            throw;
        }
    }

    /// <summary>A case-only rename goes through a temporary name: on a case-insensitive disk the destination "exists" and a direct move is refused, yet it is the rename the case-exact reference rule makes most likely.</summary>
    /// <remarks>
    /// When the second hop fails, the entry moves back from the temporary name before the failure is rethrown; if that
    /// fails too, the error names the temporary name, the only place the entry is then found.
    /// </remarks>
    internal static void Rename(UPath from, UPath to, Action<UPath, UPath> move)
    {
        if (from == to) return;
        if (!IsCaseOnlyRename(from, to))
        {
            move(from, to);
            return;
        }

        var staging = from.GetDirectory() / $"{from.GetName()}.{Guid.NewGuid():N}.moving";
        move(from, staging);
        try
        {
            move(staging, to);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try
            {
                move(staging, from);
            }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"'{from}' is now at '{staging}': renaming it to '{to}' failed ({error.Message}) and so did renaming it back ({restoreError.Message})",
                    error);
            }

            throw;
        }
    }

    /// <summary>
    /// Carries the GLBs converted from what moved to where the sources now read them, since a
    /// converted GLB is found by its source's path: left behind, a stamped conversion would be
    /// orphaned and a machine without Blender could not read the source again. That is the
    /// whole-source GLB and the directory of per-asset ones. Those of a source that changed
    /// extension require a fresh conversion, so they are deleted instead. The watcher does the
    /// same for a rename it sees made outside <c>mv</c> (Finder, the shell).
    /// </summary>
    internal static void MoveConverted(IFileSystem fileSystem, AssetProjectLayout layout, UPath from, UPath to, bool isDirectory)
    {
        if (isDirectory)
        {
            var directory = layout.EditorConverted / from.FullName[(layout.Assets.FullName.Length + 1)..];
            if (fileSystem.DirectoryExists(directory))
            {
                MoveReplacing(fileSystem, directory, layout.EditorConverted / to.FullName[(layout.Assets.FullName.Length + 1)..], fileSystem.MoveDirectory);
            }

            return;
        }

        if (!ModelSource.IsConverted(from)) return;
        var sameKind = string.Equals(from.GetExtensionWithDot(), to.GetExtensionWithDot(), StringComparison.OrdinalIgnoreCase);

        var converted = ModelSource.ConvertedPath(layout, from);
        if (fileSystem.FileExists(converted))
        {
            if (sameKind) MoveReplacing(fileSystem, converted, ModelSource.ConvertedPath(layout, to), fileSystem.MoveFile);
            else fileSystem.DeleteFile(converted);
        }

        var assets = ModelSource.ConvertedDirectory(layout, from);
        if (fileSystem.DirectoryExists(assets))
        {
            if (sameKind) MoveReplacing(fileSystem, assets, ModelSource.ConvertedDirectory(layout, to), fileSystem.MoveDirectory);
            else fileSystem.DeleteDirectory(assets, isRecursive: true);
        }
    }

    /// <summary>
    /// One warning per converted source that read a file this move took away from under it: an
    /// <c>.obj</c>'s <c>.mtl</c>, a texture a <c>.blend</c> or <c>.fbx</c> names, another <c>.blend</c>
    /// a <c>.blend</c> links. The source still
    /// names the old path, which no sidecar or reference records, so nothing here can rewrite it;
    /// its next conversion would quietly run without the file. Found through the dependencies each
    /// converted GLB is stamped with.
    /// A dependency that moved together with its source keeps its relative path and is not named.
    /// </summary>
    private static List<string> StrandedDependencies(IFileSystem fileSystem, AssetProjectLayout layout, Dictionary<string, string> mapping)
    {
        var warnings = new List<string>();
        if (mapping.Count == 0 || !fileSystem.DirectoryExists(layout.EditorConverted)) return warnings;

        foreach (var glb in fileSystem.EnumerateFiles(layout.EditorConverted, "*.glb", SearchOption.AllDirectories))
        {
            if (ConvertedSource(layout, glb) is not { } source) continue;

            IReadOnlyList<BlenderModelConverter.Dependency> dependencies;
            try
            {
                dependencies = BlenderModelConverter.StampedDependencies(fileSystem.ReadAllBytes(glb));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var dependency in dependencies)
            {
                if (Path.IsPathRooted(dependency.Path)) continue;
                var read = (source.GetDirectory() / dependency.Path).ToAbsolute();
                if (!read.IsInDirectory(layout.Assets, recursive: true) || fileSystem.FileExists(read)) continue;

                var relative = read.FullName[(layout.Assets.FullName.Length + 1)..];
                if (!mapping.TryGetValue(relative, out var now)) continue;
                var named = source.FullName[(layout.Assets.FullName.Length + 1)..];
                warnings.Add($"'{named}' reads '{relative}' by that path, which moved to '{now}'; point '{named}' at the new path and save it, or its next conversion runs without the file");
            }
        }

        return [.. warnings.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The source a converted GLB was made from: <c>&lt;source&gt;.glb</c> for a whole source, <c>&lt;source&gt;/&lt;guid&gt;.glb</c> for one asset of it; null for anything else.</summary>
    private static UPath? ConvertedSource(AssetProjectLayout layout, UPath glb)
    {
        var relative = glb.FullName[(layout.EditorConverted.FullName.Length + 1)..];
        var whole = layout.Assets / relative[..^".glb".Length];
        if (ModelSource.IsConverted(whole)) return whole;

        var slash = relative.LastIndexOf('/');
        if (slash < 0) return null;
        var parent = layout.Assets / relative[..slash];
        return ModelSource.IsConverted(parent) ? parent : (UPath?)null;
    }

    /// <summary>A move over whatever a source that once had the destination's name left there, which no source now reads.</summary>
    private static void MoveReplacing(IFileSystem fileSystem, UPath from, UPath to, Action<UPath, UPath> move)
    {
        if (!IsCaseOnlyRename(from, to))
        {
            if (fileSystem.DirectoryExists(to)) fileSystem.DeleteDirectory(to, isRecursive: true);
            else if (fileSystem.FileExists(to)) fileSystem.DeleteFile(to);
        }

        var parent = to.GetDirectory();
        if (!fileSystem.DirectoryExists(parent)) fileSystem.CreateDirectory(parent);
        Rename(from, to, move);
    }

    private static bool IsCaseOnlyRename(UPath from, UPath to)
        => from != to && string.Equals(from.FullName, to.FullName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the directory holds an entry spelled exactly as <paramref name="path"/>'s name.</summary>
    /// <remarks>
    /// For a case-only rename "exists" says nothing: a case-insensitive disk finds the source under the new spelling.
    /// The listing keeps each entry's own spelling, so an exact match there is a second entry that only a
    /// case-sensitive disk can hold, and the rename would land on it.
    /// </remarks>
    private static bool HasEntrySpelled(IFileSystem fileSystem, UPath path)
    {
        var directory = path.GetDirectory();
        if (!fileSystem.DirectoryExists(directory)) return false;

        var name = path.GetName();
        foreach (var entry in fileSystem.EnumeratePaths(directory))
        {
            if (string.Equals(entry.GetName(), name, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>Resolves <c>mv a dir/</c> to <c>dir/a</c> and refuses everything a plain rename would silently get wrong.</summary>
    private static string? Problem(IFileSystem fileSystem, AssetProjectLayout layout, ref UPath from, ref UPath to)
    {
        if (!from.IsInDirectory(layout.Assets, recursive: true)) return $"'{from}' is not under {layout.Assets}; mv moves assets only";
        if (from == layout.Assets) return "the assets directory itself cannot be moved";
        if (from == layout.Manifest) return "project.toml is the project's identity and stays where it is";
        if (SidecarMeta.IsSidecarPath(from)) return $"'{from.GetName()}' is a sidecar; move the asset it describes and the sidecar follows";

        var isDirectory = fileSystem.DirectoryExists(from);
        if (!isDirectory && !fileSystem.FileExists(from)) return $"'{from}' does not exist";

        // On a case-insensitive disk `Models` → `models` looks like a move into itself.
        var caseOnly = IsCaseOnlyRename(from, to);
        if (!caseOnly && fileSystem.DirectoryExists(to)) to = to / from.GetName();

        if (!to.IsInDirectory(layout.Assets, recursive: true)) return $"'{to}' is not under {layout.Assets}; a build cannot ship what it does not own";
        if (SidecarMeta.IsSidecarPath(to)) return $"'{to.GetName()}' would be taken for a sidecar; assets cannot end in {SidecarMeta.Suffix}";
        if (caseOnly ? HasEntrySpelled(fileSystem, to) : fileSystem.FileExists(to) || fileSystem.DirectoryExists(to)) return $"'{to}' already exists; mv never overwrites";
        if (isDirectory && !caseOnly && to.IsInDirectory(from, recursive: true)) return $"'{to}' is inside '{from}'; a directory cannot move into itself";
        if (!isDirectory && to.GetExtensionWithDot() is null or "") return $"'{to.GetName()}' has no extension; nothing in the build could handle it";
        if (!isDirectory && (caseOnly ? HasEntrySpelled(fileSystem, SidecarMeta.PathFor(to)) : fileSystem.FileExists(SidecarMeta.PathFor(to))))
        {
            return $"'{SidecarMeta.PathFor(to).GetName()}' already exists beside the destination; it would then describe two assets";
        }

        return null;
    }

    private static AssetIgnoreRules IgnoreRules(IFileSystem fileSystem, AssetProjectLayout layout)
    {
        try
        {
            return ProjectManifest.Load(fileSystem, layout.Manifest).Ignore;
        }
        catch (ProjectManifestException)
        {
            return AssetIgnoreRules.None;
        }
    }

    [LoggerMessage(EventId = 13, Level = LogLevel.Information, Message = "moved: {Source} -> {Destination}")]
    private static partial void LogMoved(ILogger logger, string source, string destination);

    [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "rewrote: {Relative}")]
    private static partial void LogRewrote(ILogger logger, string relative);
}
