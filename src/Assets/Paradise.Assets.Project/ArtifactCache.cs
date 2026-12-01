using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Zio;

namespace Paradise.Assets.Project;

/// <summary>A directory of derived artifacts addressed by the digest of their inputs.</summary>
/// <remarks>
/// One directory shared with the Blender addon (<c>.editor/cache</c>, <see cref="ArtifactDigest"/>
/// keys, <c>&lt;kind&gt;/&lt;key&gt;&lt;ext&gt;</c> entries), so artifacts with matching keys and
/// formats can be shared. Stores publish a temporary sibling by rename and preserve an existing
/// entry for the same key; callers must derive keys from all inputs. Cached bytes are trusted unless the caller
/// fetches with a check that can refuse them.
/// Fetch copies through the destination filesystem, which owns atomic publication. Recoverable
/// copy failures return a miss and attempt to delete the destination; cleanup may itself fail.
/// Cache operations may run concurrently, but callers must coordinate writes to a shared destination.
/// </remarks>
public sealed partial class ArtifactCache
{
    /// <summary>Overrides the cache location, or disables caching when set to a falsey word.</summary>
    /// <remarks>The name is the addon's, so one variable governs both tools.</remarks>
    public const string LocationEnvironmentVariable = "PARADISE_EXPORT_CACHE";

    private static readonly HashSet<string> s_disabledValues =
        new(["0", "off", "false", "no", "none"], StringComparer.OrdinalIgnoreCase);

    private readonly IFileSystem? _fileSystem;
    private readonly ILogger _log;

    // `object`, not `System.Threading.Lock`: Coyote (1.7.11) rewrites Monitor.Enter/Exit but not
    // Lock.EnterScope, so with the newer type the Coyote suite cannot control this lock and
    // reports every wait as a hang. Do not "modernize" it back.
    private readonly object _gate = new();
    private volatile bool _enabled;
    private volatile bool _prepared;

    /// <summary>Creates a cache rooted at <paramref name="root"/>.</summary>
    public ArtifactCache(IFileSystem fileSystem, UPath root, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        root.AssertNotNull(nameof(root));

        _fileSystem = fileSystem;
        _log = logger ?? NullLogger.Instance;
        _enabled = true;
        Root = root.ToAbsolute();
    }

    private ArtifactCache()
    {
        _log = NullLogger.Instance;
        _enabled = false;
    }

    /// <summary>A cache that stores nothing and misses everything.</summary>
    public static ArtifactCache Disabled { get; } = new();

    /// <summary>Whether this cache does anything. False after the root turns out to be unusable.</summary>
    public bool IsEnabled => _enabled;

    /// <summary>The cache root. Meaningless when <see cref="IsEnabled"/> is false.</summary>
    public UPath Root { get; }

    /// <summary>The cache for a project: the environment override, else <see cref="AssetProjectLayout.EditorCache"/>.</summary>
    /// <remarks>The default is project-local and cleared by <c>clean</c>; an environment override may place it elsewhere.</remarks>
    public static ArtifactCache ForProject(IFileSystem fileSystem, AssetProjectLayout layout, ILogger? logger = null)
        => ForProject(fileSystem, layout, Environment.GetEnvironmentVariable(LocationEnvironmentVariable), logger);

    /// <summary>As <see cref="ForProject(IFileSystem, AssetProjectLayout, ILogger)"/>, with the environment value passed in so tests need not mutate process state.</summary>
    public static ArtifactCache ForProject(
        IFileSystem fileSystem,
        AssetProjectLayout layout,
        string? configuredLocation,
        ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(layout);

        var configured = configuredLocation?.Trim() ?? string.Empty;
        if (s_disabledValues.Contains(configured)) return Disabled;
        if (configured.Length == 0) return new ArtifactCache(fileSystem, layout.EditorCache, logger);

        // Against the working directory, as the addon resolves it; UPath refuses a relative root.
        var location = ExpandUser(configured);
        if (!Path.IsPathRooted(location)) location = Path.GetFullPath(location);
        return new ArtifactCache(fileSystem, fileSystem.ConvertPathFromInternal(location), logger);
    }

    /// <summary>Copies the entry selected by the destination extension, returning a miss on recoverable copy failures.</summary>
    /// <remarks>Failure cleanup attempts to remove the destination but can fail; callers must not consume it after a miss.</remarks>
    public bool TryFetch(string kind, string key, IFileSystem destinationFileSystem, UPath destination)
    {
        ArgumentNullException.ThrowIfNull(destinationFileSystem);
        destination.AssertNotNull(nameof(destination));

        if (!TryGetEntryPath(kind, key, destination, out var entry)) return false;
        if (!_fileSystem!.FileExists(entry)) return false;

        try
        {
            CreateParentDirectory(destinationFileSystem, destination);

            // Opened on the destination filesystem itself, not CopyFileCross: that resolves a
            // composed filesystem down to what it wraps, so a recording or atomic mount over the
            // output never sees the write — and a fetched texture went missing from the manifest.
            using var source = _fileSystem.OpenFile(entry, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var target = destinationFileSystem.OpenFile(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
        }
        catch (Exception error) when (IsRecoverable(error))
        {
            TryDelete(destinationFileSystem, destination);
            LogReuseFailed(_log, entry, error.Message);
            return false;
        }

        return true;
    }

    /// <summary>As <see cref="TryFetch(string, string, IFileSystem, UPath)"/>, reusing the entry only when <paramref name="problem"/> finds nothing wrong with its bytes.</summary>
    /// <remarks>
    /// A rejected entry is deleted and reported as a miss, so the caller regenerates it and its <see cref="Store"/>
    /// replaces the bad bytes: a truncated or damaged entry would otherwise be copied into every build and certified
    /// as that build's output.
    /// </remarks>
    /// <param name="problem">Why the bytes are not a usable artifact, or null when they are.</param>
    public bool TryFetch(string kind, string key, IFileSystem destinationFileSystem, UPath destination, Func<byte[], string?> problem)
    {
        ArgumentNullException.ThrowIfNull(destinationFileSystem);
        ArgumentNullException.ThrowIfNull(problem);
        destination.AssertNotNull(nameof(destination));

        if (!TryGetEntryPath(kind, key, destination, out var entry)) return false;
        if (!_fileSystem!.FileExists(entry)) return false;

        try
        {
            var bytes = _fileSystem.ReadAllBytes(entry);
            if (problem(bytes) is { } reason)
            {
                LogCorrupt(_log, entry, reason);
                TryDelete(_fileSystem, entry);
                return false;
            }

            CreateParentDirectory(destinationFileSystem, destination);
            using var target = destinationFileSystem.OpenFile(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            target.Write(bytes);
        }
        catch (Exception error) when (IsRecoverable(error))
        {
            TryDelete(destinationFileSystem, destination);
            LogReuseFailed(_log, entry, error.Message);
            return false;
        }

        return true;
    }

    /// <summary>Copies <paramref name="source"/> into the cache, logging recoverable copy or publication failures.</summary>
    /// <remarks>
    /// The entry's extension comes from <paramref name="source"/> so the cache is browsable, which
    /// means a kind must use one extension consistently: storing <c>.ktx2</c> and fetching with a
    /// <c>.png</c> destination misses silently forever. Fold a varying extension into the kind.
    /// </remarks>
    public void Store(string kind, string key, IFileSystem sourceFileSystem, UPath source)
    {
        ArgumentNullException.ThrowIfNull(sourceFileSystem);
        source.AssertNotNull(nameof(source));

        if (!TryGetEntryPath(kind, key, source, out var entry)) return;
        if (!sourceFileSystem.FileExists(source)) return;

        var directory = entry.GetDirectory();
        var temporary = directory / $"{key}.{Guid.NewGuid():N}.partial";
        try
        {
            if (!_fileSystem!.DirectoryExists(directory)) _fileSystem.CreateDirectory(directory);
            sourceFileSystem.CopyFileCross(source, _fileSystem, temporary, overwrite: false);

            try
            {
                _fileSystem.MoveFile(temporary, entry);
            }
            catch (IOException)
            {
                // Decided in the catch body, NOT a `when` filter: filters run before the throw
                // site's finally blocks, i.e. while MoveFile still holds the filesystem's
                // internal lock — on MemoryFileSystem, FileExists there deadlocks the thread.
                if (!_fileSystem.FileExists(entry)) throw;

                // Another writer landed the same key first. Under content addressing its entry
                // holds these very bytes, so keeping it equals overwriting and avoids a window
                // where the entry is absent — which is why Zio's lack of an atomic
                // replace-if-exists (the Python side's os.replace) does not matter here.
            }
        }
        catch (Exception error) when (IsRecoverable(error))
        {
            LogStoreFailed(_log, source, error.Message);
        }
        finally
        {
            TryDeleteTemporary(temporary);
        }
    }

    private bool TryGetEntryPath(string kind, string key, UPath like, out UPath entry)
    {
        RequireName(kind, nameof(kind));
        RequireName(key, nameof(key));

        entry = default;
        if (!_enabled) return false;
        Prepare();
        if (!_enabled) return false;

        entry = Root / kind / (key + like.GetExtensionWithDot());
        return true;
    }

    private void Prepare()
    {
        if (_prepared) return;

        lock (_gate)
        {
            if (_prepared) return;

            try
            {
                if (!_fileSystem!.DirectoryExists(Root)) _fileSystem.CreateDirectory(Root);

                var marker = Root / ".gitignore";
                // Written as bytes so the contents are exactly "*\n" on every platform: no BOM,
                // and no CRLF that would make the file differ from the addon's.
                if (!_fileSystem.FileExists(marker)) _fileSystem.WriteAllBytes(marker, "*\n"u8.ToArray());
            }
            catch (Exception error) when (IsRecoverable(error))
            {
                _enabled = false;
                LogRootUnusable(_log, Root, error.Message);
            }

            _prepared = true;
        }
    }

    private void TryDeleteTemporary(UPath temporary) => TryDelete(_fileSystem!, temporary);

    private static void TryDelete(IFileSystem fileSystem, UPath path)
    {
        try
        {
            if (fileSystem.FileExists(path)) fileSystem.DeleteFile(path);
        }
        catch (Exception error) when (IsRecoverable(error))
        {
        }
    }

    /// <summary>Kind and key are joined into a path: a separator or a dot-name would address something outside the entry's directory.</summary>
    private static void RequireName(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, parameterName);
        if (value is "." or "..")
        {
            throw new ArgumentException($"'{value}' is not a cache name.", parameterName);
        }

        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') continue;
            throw new ArgumentException($"'{value}' is not a cache name: only letters, digits, '_', '-' and '.' are allowed.", parameterName);
        }
    }

    private static void CreateParentDirectory(IFileSystem fileSystem, UPath path)
    {
        var directory = path.GetDirectory();
        if (!directory.IsNull && !directory.IsEmpty && !fileSystem.DirectoryExists(directory))
        {
            fileSystem.CreateDirectory(directory);
        }
    }

    private static string ExpandUser(string path)
    {
        if (path.Length == 0 || path[0] != '~') return path;
        if (path.Length > 1 && path[1] is not ('/' or '\\')) return path;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length == 0 ? path : home + path[1..];
    }

    private static bool IsRecoverable(Exception error) => error is IOException or UnauthorizedAccessException;

    // A message per site, each taking its UPath WHOLE, rather than one Warn(string) funnel every
    // caller interpolated into first. The funnel could not help doing the thing this seam exists
    // to prevent: by the time a path reached it, it was a string, and the host's renderer never
    // saw it — so cache warnings printed raw mount paths (`/mnt/c/proj/...`) in the middle of a
    // build whose every other line printed host or project-relative ones.

    [LoggerMessage(EventId = 20, Level = LogLevel.Warning, Message = "Artifact cache: could not reuse '{Entry}' ({Reason}); regenerating.")]
    private static partial void LogReuseFailed(ILogger logger, UPath entry, string reason);

    [LoggerMessage(EventId = 21, Level = LogLevel.Warning, Message = "Artifact cache: could not store '{Source}' ({Reason}).")]
    private static partial void LogStoreFailed(ILogger logger, UPath source, string reason);

    [LoggerMessage(EventId = 22, Level = LogLevel.Warning, Message = "Artifact cache: '{Root}' is unusable ({Reason}); caching is off.")]
    private static partial void LogRootUnusable(ILogger logger, UPath root, string reason);

    [LoggerMessage(EventId = 23, Level = LogLevel.Warning, Message = "Artifact cache: '{Entry}' is corrupt ({Reason}); discarding it and regenerating.")]
    private static partial void LogCorrupt(ILogger logger, UPath entry, string reason);
}
