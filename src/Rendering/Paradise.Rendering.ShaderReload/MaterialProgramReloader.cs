using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.Pbr;

namespace Paradise.Rendering.ShaderReload;

/// <summary>Shader hot reload for a <see cref="PbrRenderer"/>'s custom material programs, surface shaders and its own
/// programs: a changed shader, or a changed file it includes, compiles again in the background and replaces its program
/// between frames.</summary>
/// <remarks>
/// <para>A development tool, off unless a host creates one; Release builds do not copy the manifest it reads. A host
/// turns it on with the manifest of the assembly whose shaders it registered, watches each program it wants to edit,
/// and applies what compiled before each frame:</para>
/// <code>
/// using var reload = new MaterialProgramReloader(pbr, SlangShaderManifest.ForAssembly(typeof(Game).Assembly), logger);
/// var water = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(Game).Assembly, "Shaders.water"));
/// reload.Watch(water, "water");
/// // each frame, on the render thread:
/// reload.ApplyPending();
/// pbr.RenderFrame(scene);
/// </code>
/// <para>A surface shader (<see cref="PbrRenderer.RegisterSurfaceShader"/>) is watched the same way, by its name: an edit
/// to its file generates and compiles its programs again, as the build does, and
/// <see cref="PbrRenderer.ReloadSurfaceShader"/> replaces them together.</para>
/// <para>The engine's own programs (<c>pbr</c>, <c>shadow</c>, <c>bloom</c>, …) are watched by name with
/// <see cref="WatchEngineProgram(string)"/>, or all at once with <see cref="WatchEnginePrograms"/>, and replaced with
/// <see cref="PbrRenderer.ReloadEngineProgram"/>. They compile from <c>Paradise.Rendering.Pbr</c>'s own manifest, which
/// a build of the engine from source copies beside the application (a project reference, outside Release); the packages
/// carry none.</para>
/// <para>The frame never waits for a compile. A compile error, or a program <see cref="PbrRenderer.ReloadMaterialProgram(int, ShaderProgramDesc)"/>
/// or <see cref="PbrRenderer.ReloadSurfaceShader"/> refuses (a changed group-2 layout, one the frame's layout rejects, or
/// a surface's vertex hook added or removed), is logged and leaves the registered program drawing; saving a fixed file
/// recovers. Materials, their IDs and their bind groups stay as they are.</para>
/// </remarks>
public sealed partial class MaterialProgramReloader : IDisposable
{
    private readonly PbrRenderer _renderer;
    private readonly SlangShaderManifest _manifest;
    private readonly ILogger _logger;
    private readonly ShaderWatcher _watcher;
    private readonly ShaderWatcherOptions? _options;
    private readonly List<ShaderReloadResult> _results = [];
    // The engine's programs, watched by a watcher of their own over the engine's manifest, keyed by name.
    private SlangShaderManifest? _engineManifest;
    private ShaderWatcher? _engineWatcher;
    private readonly Dictionary<string, int> _engineKeys = new(StringComparer.Ordinal);
    private readonly List<string> _engineNames = [];

    public MaterialProgramReloader(PbrRenderer renderer, SlangShaderManifest manifest, ILogger logger, ShaderWatcherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(logger);
        _renderer = renderer;
        _manifest = manifest;
        _logger = logger;
        _options = options;
        _watcher = new ShaderWatcher(new SlangCompiler(manifest), logger, options);
    }

    /// <summary>Programs queued or compiling.</summary>
    public int Outstanding => _watcher.Outstanding + (_engineWatcher?.Outstanding ?? 0);

    /// <summary>What the engine's own programs compile with: <c>Paradise.Rendering.Pbr</c>'s manifest beside the
    /// application unless set.</summary>
    /// <exception cref="FileNotFoundException">Read unset, and the build copied no engine manifest: the engine came from
    /// its packages, or was built in Release.</exception>
    public SlangShaderManifest EngineManifest
    {
        get => _engineManifest ??= SlangShaderManifest.ForAssembly(typeof(PbrRenderer).Assembly);
        init => _engineManifest = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Replaces custom program <paramref name="programId"/> whenever the manifest's shader
    /// <paramref name="shaderName"/>, or a file it includes, changes; where it names a surface shader, the surface's
    /// programs whenever its file, or a file they include, changes.</summary>
    public void Watch(int programId, string shaderName)
    {
        if (_manifest.FindSurface(shaderName) is { } surface) Watch(programId, surface);
        else Watch(programId, _manifest.Find(shaderName));
    }

    /// <summary>Replaces custom program <paramref name="programId"/> whenever <paramref name="shader"/>, or a file it
    /// includes, changes; compiled with the manifest's compiler and include directories.</summary>
    public void Watch(int programId, SlangShaderSource shader)
    {
        ArgumentNullException.ThrowIfNull(shader);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(programId);
        _watcher.Watch(programId, [shader]);
    }

    /// <summary>Replaces custom program <paramref name="programId"/> and its record program
    /// (<see cref="MaterialProgramOptions.RecordProgram"/>) together whenever either shader, or a file one includes, changes, so
    /// that its materials keep drawing from their records.</summary>
    /// <remarks>Watched without its record program, a program registered with one is left without it by its first edit, and
    /// its materials draw from their bind groups from then on.</remarks>
    public void Watch(int programId, SlangShaderSource shader, SlangShaderSource recordShader)
    {
        ArgumentNullException.ThrowIfNull(shader);
        ArgumentNullException.ThrowIfNull(recordShader);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(programId);
        _watcher.Watch(programId, [shader, recordShader]);
    }

    /// <summary>Replaces surface shader <paramref name="programId"/>'s programs whenever <paramref name="surface"/>'s
    /// file, or a file its programs include, changes; generated and compiled with the manifest's compiler and include
    /// directories, as the build generates and compiles them: its record programs too, where the build made them.</summary>
    public void Watch(int programId, SlangSurfaceSource surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(programId);
        _watcher.Watch(programId, surface);
    }

    /// <summary>Stops replacing <paramref name="programId"/>; call it before releasing the program.</summary>
    public bool Unwatch(int programId) => _watcher.Unwatch(programId);

    /// <summary>Replaces the engine's program <paramref name="shaderName"/> (<c>pbr</c>, <c>shadow</c>, <c>bloom</c>, …)
    /// whenever its source, or a file it includes, changes.</summary>
    public void WatchEngineProgram(string shaderName) => WatchEngineProgram(EngineManifest.Find(shaderName));

    /// <summary>Replaces the engine's program <c>Shaders.&lt;name&gt;</c> of <paramref name="shader"/> whenever
    /// <paramref name="shader"/>, or a file it includes, changes; compiled with <see cref="EngineManifest"/>'s compiler
    /// and include directories.</summary>
    public void WatchEngineProgram(SlangShaderSource shader)
    {
        ArgumentNullException.ThrowIfNull(shader);
        if (!_engineKeys.TryGetValue(shader.Name, out var key))
        {
            key = _engineNames.Count;
            _engineNames.Add(shader.Name);
            _engineKeys.Add(shader.Name, key);
        }

        _engineWatcher ??= new ShaderWatcher(new SlangCompiler(EngineManifest), _logger, _options);
        _engineWatcher.Watch(key, [shader]);
    }

    /// <summary>Watches every program of <see cref="EngineManifest"/>, as <see cref="WatchEngineProgram(string)"/>
    /// watches one; each compiles once in the background to learn what it includes.</summary>
    public void WatchEnginePrograms()
    {
        foreach (var shader in EngineManifest.Shaders) WatchEngineProgram(shader);
    }

    /// <summary>Stops replacing the engine's program <paramref name="shaderName"/>.</summary>
    public bool UnwatchEngineProgram(string shaderName) =>
        _engineKeys.TryGetValue(shaderName, out var key) && _engineWatcher!.Unwatch(key);

    /// <summary>Replaces every watched program that compiled since the last call; call it on the render thread
    /// between frames. Never waits for a compile.</summary>
    /// <returns>How many programs it replaced.</returns>
    public int ApplyPending() => ApplyMaterialPrograms() + ApplyEnginePrograms();

    private int ApplyMaterialPrograms()
    {
        _results.Clear();
        _watcher.TakeCompiled(_results);
        var replaced = 0;
        foreach (var result in _results)
        {
            // A failed compile was logged with its diagnostics when it failed.
            if (!result.Succeeded) continue;
            var name = result.Surface?.Surface.Name ?? result.Compilations[0].Shader.Name;
            try
            {
                if (result.Surface?.Shader is { } surface) _renderer.ReloadSurfaceShader(result.Key, surface);
                else if (result.Compilations.Count > 1)
                    _renderer.ReloadMaterialProgram(result.Key, result.Compilations[0].Program!, result.Compilations[1].Program!);
                else _renderer.ReloadMaterialProgram(result.Key, result.Compilations[0].Program!);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                LogRefused(_logger, result.Key, name, error.Message);
                continue;
            }

            replaced++;
            LogReplaced(_logger, result.Key, name, (long)Stopwatch.GetElapsedTime(result.ChangeTimestamp).TotalMilliseconds);
        }

        _results.Clear();
        return replaced;
    }

    private int ApplyEnginePrograms()
    {
        if (_engineWatcher is null) return 0;
        _results.Clear();
        _engineWatcher.TakeCompiled(_results);
        var replaced = 0;
        foreach (var result in _results)
        {
            if (!result.Succeeded) continue;
            var name = "Shaders." + _engineNames[result.Key];
            try
            {
                _renderer.ReloadEngineProgram(name, result.Compilations[0].Program!);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                LogEngineRefused(_logger, name, error.Message);
                continue;
            }

            replaced++;
            LogEngineReplaced(_logger, name, (long)Stopwatch.GetElapsedTime(result.ChangeTimestamp).TotalMilliseconds);
        }

        _results.Clear();
        return replaced;
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _engineWatcher?.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Engine program {Program} now draws with its edited source, {Milliseconds} ms after the change.")]
    private static partial void LogEngineReplaced(ILogger logger, string program, long milliseconds);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Engine program {Program} keeps drawing as it was: its edited source compiled but was refused. {Reason}")]
    private static partial void LogEngineRefused(ILogger logger, string program, string reason);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Material program {ProgramId} now draws with shader {Shader}, {Milliseconds} ms after the change.")]
    private static partial void LogReplaced(ILogger logger, int programId, string shader, long milliseconds);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Material program {ProgramId} keeps drawing with the shaders it had: shader {Shader} compiled but was refused. {Reason}")]
    private static partial void LogRefused(ILogger logger, int programId, string shader, string reason);
}
