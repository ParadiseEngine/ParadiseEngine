using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.Pbr;

namespace Paradise.Rendering.ShaderReload;

/// <summary>Shader hot reload for a <see cref="PbrRenderer"/>'s custom material programs: a changed shader, or a
/// changed file it includes, compiles again in the background and replaces its program between frames.</summary>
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
/// to its file generates and compiles its three programs again, as the build does, and
/// <see cref="PbrRenderer.ReloadSurfaceShader"/> replaces them together.</para>
/// <para>The frame never waits for a compile. A compile error, or a program <see cref="PbrRenderer.ReloadMaterialProgram"/>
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
    private readonly List<ShaderReloadResult> _results = [];

    public MaterialProgramReloader(PbrRenderer renderer, SlangShaderManifest manifest, ILogger logger, ShaderWatcherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(logger);
        _renderer = renderer;
        _manifest = manifest;
        _logger = logger;
        _watcher = new ShaderWatcher(new SlangCompiler(manifest), logger, options);
    }

    /// <summary>Programs queued or compiling.</summary>
    public int Outstanding => _watcher.Outstanding;

    /// <summary>Replaces custom program <paramref name="programId"/> whenever the manifest's shader
    /// <paramref name="shaderName"/>, or a file it includes, changes; where it names a surface shader, the surface's
    /// three programs whenever its file, or a file they include, changes.</summary>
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

    /// <summary>Replaces surface shader <paramref name="programId"/>'s programs whenever <paramref name="surface"/>'s
    /// file, or a file its programs include, changes; generated and compiled with the manifest's compiler and include
    /// directories, as the build generates and compiles them.</summary>
    public void Watch(int programId, SlangSurfaceSource surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(programId);
        _watcher.Watch(programId, surface);
    }

    /// <summary>Stops replacing <paramref name="programId"/>; call it before releasing the program.</summary>
    public bool Unwatch(int programId) => _watcher.Unwatch(programId);

    /// <summary>Replaces every watched program that compiled since the last call; call it on the render thread
    /// between frames. Never waits for a compile.</summary>
    /// <returns>How many programs it replaced.</returns>
    public int ApplyPending()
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

    public void Dispose() => _watcher.Dispose();

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Material program {ProgramId} now draws with shader {Shader}, {Milliseconds} ms after the change.")]
    private static partial void LogReplaced(ILogger logger, int programId, string shader, long milliseconds);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Material program {ProgramId} keeps drawing with the shaders it had: shader {Shader} compiled but was refused. {Reason}")]
    private static partial void LogRefused(ILogger logger, int programId, string shader, string reason);
}
