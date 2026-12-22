using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Paradise.Rendering.ShaderReload;

/// <summary>How a <see cref="ShaderWatcher"/> waits, compiles and where it writes.</summary>
public sealed record ShaderWatcherOptions
{
    /// <summary>How long the files a program depends on must be left alone before it compiles: an editor's save is
    /// several file events.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>How many programs compile at once.</summary>
    public int MaxConcurrentCompiles { get; init; } = 2;

    /// <summary>Where compiles write their outputs; a directory of the process's own under the temporary directory
    /// when null, deleted when the watcher is.</summary>
    public string? OutputDirectory { get; init; }
}

/// <summary>A watched program compiled again after a change to one of the files it depends on.</summary>
public sealed class ShaderReloadResult
{
    internal ShaderReloadResult(int key, IReadOnlyList<SlangCompilation> compilations, long changeTimestamp)
    {
        Key = key;
        Compilations = compilations;
        ChangeTimestamp = changeTimestamp;
    }

    /// <summary>The key it was watched under.</summary>
    public int Key { get; }

    /// <summary>One compile per shader it was watched with, in that order; a surface shader's three programs, as
    /// <see cref="SlangSurfaceCompilation.Programs"/> lists them.</summary>
    public IReadOnlyList<SlangCompilation> Compilations { get; }

    /// <summary>The surface shader's generation and compile, for a key watched with one; null otherwise.</summary>
    public SlangSurfaceCompilation? Surface { get; init; }

    /// <summary>Whether every shader compiled: a program is replaced with all of them or none.</summary>
    public bool Succeeded => Compilations.All(static compilation => compilation.Succeeded);

    /// <summary>The <see cref="Stopwatch.GetTimestamp"/> of the first file event that led to this compile.</summary>
    public long ChangeTimestamp { get; }

    /// <summary>The watch it came from, and the changes it had seen when it started: what its hand-over meets.</summary>
    internal object? Origin { get; init; }
    internal int Requested { get; init; }
}

/// <summary>Watches shader sources and everything they include, and compiles a program again, off the calling
/// thread, once the files it depends on have been left alone for <see cref="ShaderWatcherOptions.Debounce"/>.</summary>
/// <remarks>A program is watched under a key with one shader or several that are replaced together, or with a surface
/// shader, whose programs are generated again before each compile (<see cref="SlangCompiler.CompileSurface"/>). What it
/// depends on is slangc's own dependency output: on <c>Watch</c> each program compiles once to learn it, and every
/// compile after updates it, so an edit to a shared header recompiles exactly the programs that include it.
/// A failed compile is logged with the compiler's diagnostics and keeps the files it depended on before. Results wait
/// for <see cref="TakeCompiled"/>, which never blocks: call it from the frame thread between frames.</remarks>
public sealed partial class ShaderWatcher : IDisposable
{
    private static readonly StringComparer s_paths = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly object _gate = new();
    private readonly SlangCompiler _compiler;
    private readonly ILogger _logger;
    private readonly TimeSpan _debounce;
    private readonly string _outputRoot;
    private readonly bool _ownsOutput;
    private readonly ShaderReloadQueue<ShaderReloadResult> _queue;
    private readonly Timer _timer;
    private readonly Dictionary<int, Watched> _watched = [];
    private readonly Dictionary<string, FileSystemWatcher> _directories = new(s_paths);
    private readonly HashSet<int> _changed = [];
    private long _firstChange;
    private bool _disposed;

    private sealed class Watched(IReadOnlyList<SlangShaderSource> shaders, SlangSurfaceSource? surface = null)
    {
        public IReadOnlyList<SlangShaderSource> Shaders { get; } = shaders;
        public SlangSurfaceSource? Surface { get; } = surface;

        public HashSet<string> Dependencies { get; set; } = new(surface is null
            ? shaders.Select(static shader => Path.GetFullPath(shader.Path))
            : [Path.GetFullPath(surface.Path)], s_paths);

        /// <summary>The content of each dependency as the last compile read it; an event for a file that still holds
        /// it changes nothing.</summary>
        /// <remarks>File events arrive late and repeat (macOS delivers some for writes made before the watch), and
        /// a compile already read whatever they announce. Content, not write time and length: an edit within one
        /// tick of a coarse clock that keeps the length is still an edit.</remarks>
        public Dictionary<string, FileStamp> Stamps { get; set; } = new(s_paths);

        /// <summary>Changes flushed for compiling, counted, and the count the last result taken had seen.</summary>
        /// <remarks>A run hands over only what a change asked for: the first compile, or a run again of a program watched anew
        /// while its compile ran, asked for nothing. <see cref="Delivered"/> moves only when a result is taken: a run the
        /// queue dropped, superseded by a change that came while it ran, met nothing, and the run after it still sees the
        /// changes unmet.</remarks>
        public int Requested { get; set; }
        public int Delivered { get; set; }
        public long ChangeTimestamp { get; set; }
    }

    /// <summary>A hash of a file's content; <see cref="Unknown"/> when it could not be read, which equals no other.</summary>
    private readonly record struct FileStamp(string? Hash)
    {
        public static FileStamp Unknown => new(null);

        public bool Equals(FileStamp other) => Hash is not null && string.Equals(Hash, other.Hash, StringComparison.Ordinal);

        public override int GetHashCode() => Hash is null ? 0 : StringComparer.Ordinal.GetHashCode(Hash);

        public static FileStamp Of(string path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return new FileStamp(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Missing, or held by the editor saving it: an event for it is taken as an edit.
                return Unknown;
            }
        }
    }

    public ShaderWatcher(SlangCompiler compiler, ILogger logger, ShaderWatcherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(logger);
        options ??= new ShaderWatcherOptions();
        _compiler = compiler;
        _logger = logger;
        _debounce = options.Debounce;
        _ownsOutput = options.OutputDirectory is null;
        _outputRoot = Path.GetFullPath(options.OutputDirectory ?? Path.Combine(Path.GetTempPath(), "paradise-shader-reload",
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")));
        _queue = new ShaderReloadQueue<ShaderReloadResult>(Compile, options.MaxConcurrentCompiles);
        _timer = new Timer(static state => ((ShaderWatcher)state!).Flush(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Programs queued or compiling.</summary>
    public int Outstanding => _queue.Outstanding;

    /// <summary>Watches the program <paramref name="shaders"/> make up under <paramref name="key"/>, replacing what
    /// it watched before, and compiles it once in the background to learn what it includes.</summary>
    /// <remarks>That first compile hands nothing over: the program it gives is the one the build gave. Nor does a compile
    /// a change did not ask for, such as the one a key watched again while its first compile ran gets.</remarks>
    public void Watch(int key, IReadOnlyList<SlangShaderSource> shaders)
    {
        ArgumentNullException.ThrowIfNull(shaders);
        if (shaders.Count == 0) throw new ArgumentException("A watched program needs at least one shader.", nameof(shaders));
        Watch(key, new Watched([.. shaders]));
    }

    /// <summary>Watches the programs <paramref name="surface"/> generates under <paramref name="key"/>, replacing what
    /// it watched before: an edit to its file, or to a file its programs include, generates and compiles all three
    /// again. Like <see cref="Watch(int, IReadOnlyList{SlangShaderSource})"/>, it compiles once in the background to
    /// learn what they include, and that compile hands nothing over.</summary>
    public void Watch(int key, SlangSurfaceSource surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        Watch(key, new Watched([], surface));
    }

    private void Watch(int key, Watched watched)
    {
        foreach (var source in watched.Dependencies) watched.Stamps[source] = FileStamp.Of(source);
        FileSystemWatcher[] retired;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _watched[key] = watched;
            retired = RefreshDirectories();
            _queue.Enqueue(key);
        }

        Retire(retired);
    }

    /// <summary>Stops watching <paramref name="key"/>; a compile of it already running hands nothing over.</summary>
    public bool Unwatch(int key)
    {
        FileSystemWatcher[] retired;
        lock (_gate)
        {
            if (_disposed || !_watched.Remove(key)) return false;
            _changed.Remove(key);
            _queue.Forget(key);
            retired = RefreshDirectories();
        }

        Retire(retired);
        return true;
    }

    /// <summary>Moves the programs compiled since the last take into <paramref name="results"/>, failed ones included;
    /// never waits for a compile.</summary>
    public void TakeCompiled(List<ShaderReloadResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var first = results.Count;
        _queue.TakeFinished(results);
        lock (_gate)
        {
            for (var i = first; i < results.Count; i++)
            {
                if (results[i].Origin is Watched watched) watched.Delivered = Math.Max(watched.Delivered, results[i].Requested);
            }
        }
    }

    /// <summary>Runs as a compile of a key starts, before it reads anything: where a test lands an event.</summary>
    internal Action<int>? CompileStartingForTest { get; set; }

    /// <summary>Records a change to <paramref name="path"/>, as a file event does, and restarts the debounce.</summary>
    internal void NotifyChanged(string path)
    {
        var full = Path.GetFullPath(path);
        lock (_gate)
        {
            if (_disposed || !_watched.Values.Any(watched => watched.Dependencies.Contains(full))) return;
        }

        var stamp = FileStamp.Of(full);
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (key, watched) in _watched)
            {
                if (!watched.Dependencies.Contains(full)
                    || (watched.Stamps.TryGetValue(full, out var known) && known == stamp)) continue;
                MarkChanged(key);
            }
        }
    }

    /// <summary>Queues <paramref name="key"/> for the next flush and restarts the debounce; under the lock.</summary>
    private void MarkChanged(int key)
    {
        if (_changed.Count == 0) _firstChange = Stopwatch.GetTimestamp();
        if (_changed.Add(key)) _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
    }

    internal void Flush()
    {
        lock (_gate)
        {
            if (_disposed || _changed.Count == 0) return;
            foreach (var key in _changed)
            {
                if (!_watched.TryGetValue(key, out var watched)) continue;
                watched.ChangeTimestamp = _firstChange;
                watched.Requested++;
                _queue.Enqueue(key);
            }

            _changed.Clear();
        }
    }

    private ShaderReloadResult? Compile(int key, CancellationToken cancellationToken)
    {
        CompileStartingForTest?.Invoke(key);
        Watched? watched;
        string[] known;
        int requested;
        lock (_gate)
        {
            if (!_watched.TryGetValue(key, out watched)) return null;
            known = [.. watched.Dependencies];
            requested = watched.Requested;
        }

        // What the compile is about to read: an event for a write before this is already compiled.
        var started = DateTime.UtcNow;
        var stamps = new Dictionary<string, FileStamp>(s_paths);
        foreach (var file in known) stamps[file] = FileStamp.Of(file);
        lock (_gate)
        {
            if (_watched.TryGetValue(key, out var current) && current == watched) watched.Stamps = stamps;
        }

        var directory = Path.Combine(_outputRoot, key.ToString(CultureInfo.InvariantCulture));
        SlangSurfaceCompilation? surface = null;
        IReadOnlyList<SlangCompilation> compilations;
        IEnumerable<string> compiledDependencies;
        if (watched.Surface is { } surfaceSource)
        {
            surface = CompileSurface(surfaceSource, directory, cancellationToken);
            compilations = surface.Programs;
            compiledDependencies = surface.Dependencies;
        }
        else
        {
            var each = new SlangCompilation[watched.Shaders.Count];
            for (var i = 0; i < each.Length; i++)
                each[i] = CompileOne(watched.Shaders[i], directory, cancellationToken);
            compilations = each;
            compiledDependencies = each.SelectMany(static compilation => compilation.Dependencies);
        }

        // Files the compile found it includes, stamped unless they changed while it ran, so a late event for a write
        // before it is not taken for an edit.
        var discovered = new Dictionary<string, FileStamp>(s_paths);
        var changedWhileCompiling = false;
        foreach (var file in compiledDependencies)
        {
            if (stamps.ContainsKey(file)) continue;
            if (File.GetLastWriteTimeUtc(file) < started) discovered[file] = FileStamp.Of(file);
            else changedWhileCompiling = true;
        }

        bool deliver;
        long changed;
        FileSystemWatcher[] retired;
        lock (_gate)
        {
            if (!_watched.TryGetValue(key, out var current) || current != watched) return null;
            deliver = requested > watched.Delivered;
            changed = watched.ChangeTimestamp;
            var dependencies = new HashSet<string>(compiledDependencies, s_paths);
            // A failed compile names only its source; what it included before may be what is broken.
            if (compilations.Any(static compilation => !compilation.Succeeded)) dependencies.UnionWith(watched.Dependencies);

            watched.Dependencies = dependencies;
            foreach (var (file, stamp) in discovered) watched.Stamps.TryAdd(file, stamp);
            retired = RefreshDirectories();
            // A file it found it includes was written while it ran, before anything watched it: compile again.
            if (changedWhileCompiling) MarkChanged(key);
        }

        Retire(retired);

        foreach (var compilation in compilations)
        {
            if (compilation.Succeeded)
                LogCompiled(_logger, compilation.Shader.Name, (long)compilation.Duration.TotalMilliseconds);
            else
                LogCompileFailed(_logger, compilation.Shader.Name, compilation.Diagnostics);
        }

        return deliver
            ? new ShaderReloadResult(key, compilations, changed) { Surface = surface, Origin = watched, Requested = requested }
            : null;
    }

    private SlangSurfaceCompilation CompileSurface(SlangSurfaceSource surface, string directory, CancellationToken cancellationToken)
    {
        try
        {
            return _compiler.CompileSurface(surface, directory, cancellationToken);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException)
        {
            return SlangSurfaceCompilation.Failed(surface, error.Message);
        }
    }

    private SlangCompilation CompileOne(SlangShaderSource shader, string directory, CancellationToken cancellationToken)
    {
        try
        {
            return _compiler.Compile(shader, directory, cancellationToken);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException)
        {
            return SlangCompilation.Failed(shader, [Path.GetFullPath(shader.Path)], error.Message, TimeSpan.Zero);
        }
    }

    /// <summary>Keeps one file-system watcher on each directory that holds a file a watched program depends on, and
    /// returns those no longer needed, to dispose outside the lock their events take.</summary>
    private FileSystemWatcher[] RefreshDirectories()
    {
        var needed = new HashSet<string>(s_paths);
        foreach (var watched in _watched.Values)
        {
            foreach (var file in watched.Dependencies)
            {
                if (Path.GetDirectoryName(file) is { } directory && Directory.Exists(directory)) needed.Add(directory);
            }
        }

        var unneeded = _directories.Keys.Where(directory => !needed.Contains(directory)).ToArray();
        var retired = new FileSystemWatcher[unneeded.Length];
        for (var i = 0; i < unneeded.Length; i++) _directories.Remove(unneeded[i], out retired[i]!);

        foreach (var directory in needed)
        {
            if (_directories.ContainsKey(directory)) continue;
            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            // Editors save in place, or write a temporary file and rename it over the source.
            watcher.Changed += OnFileEvent;
            watcher.Created += OnFileEvent;
            watcher.Renamed += OnFileEvent;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _directories.Add(directory, watcher);
        }

        return retired;
    }

    private static void Retire(FileSystemWatcher[] watchers)
    {
        foreach (var watcher in watchers) watcher.Dispose();
    }

    private void OnFileEvent(object sender, FileSystemEventArgs change) => NotifyChanged(change.FullPath);

    private void OnWatcherError(object sender, ErrorEventArgs error) =>
        LogWatcherError(_logger, ((FileSystemWatcher)sender).Path, error.GetException().Message);

    public void Dispose()
    {
        FileSystemWatcher[] watchers;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _watched.Clear();
            _changed.Clear();
            watchers = [.. _directories.Values];
            _directories.Clear();
        }

        Retire(watchers);
        _timer.Dispose();
        _queue.Dispose();
        if (_ownsOutput && Directory.Exists(_outputRoot))
        {
            try
            {
                Directory.Delete(_outputRoot, recursive: true);
            }
            catch (IOException)
            {
                // A compile's files still open on Windows; the temporary directory is the system's to clean.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Shader {Shader} compiled in {Milliseconds} ms.")]
    private static partial void LogCompiled(ILogger logger, string shader, long milliseconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Shader {Shader} failed to compile; its program keeps drawing with the shaders it had:\n{Diagnostics}")]
    private static partial void LogCompileFailed(ILogger logger, string shader, string diagnostics);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Watching {Directory} for shader changes failed: {Reason}. Edits made meanwhile may be missed.")]
    private static partial void LogWatcherError(ILogger logger, string directory, string reason);
}
