using System.Diagnostics;
using System.Text;
using Paradise.Slang;

namespace Paradise.Rendering.ShaderReload;

/// <summary>Compiles a project's shaders at run time exactly as its build compiled them: the build's slangc and
/// arguments, from its <see cref="SlangShaderManifest"/>, and the build's WGSL patch.</summary>
/// <remarks>For the same inputs the files it writes are byte for byte the ones <c>Slang.targets</c> embeds. It runs
/// the compiler synchronously on the calling thread; <see cref="ShaderWatcher"/> calls it off the render
/// thread.</remarks>
public sealed partial class SlangCompiler
{
    public SlangCompiler(SlangShaderManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Manifest = manifest;
    }

    public SlangShaderManifest Manifest { get; }

    /// <summary>Compiles <paramref name="shader"/> into <paramref name="outputDirectory"/>, writing
    /// <c>&lt;name&gt;.wgsl</c>, <c>.spv</c> (when the build emits SPIR-V), <c>.reflection.json</c> and
    /// <c>.raw-reflection.json</c> as the build does, and loads them.</summary>
    /// <returns>The program, or the compiler's diagnostics when it failed; never throws for a shader that does not
    /// compile.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled; the compiler
    /// was stopped.</exception>
    public SlangCompilation Compile(SlangShaderSource shader, string outputDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shader);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        var started = Stopwatch.GetTimestamp();
        Directory.CreateDirectory(outputDirectory);
        var stem = Path.Combine(Path.GetFullPath(outputDirectory), shader.Name);
        var wgslPath = stem + ".wgsl";
        var spirvPath = stem + ".spv";
        var reflectionPath = stem + ".reflection.json";
        var dependencyPath = stem + ".d";
        foreach (var stale in new[] { wgslPath, spirvPath, reflectionPath, stem + ".raw-reflection.json", dependencyPath })
            File.Delete(stale);

        var (exitCode, output) = Run(Arguments(shader, outputDirectory, dependencyPath), cancellationToken);
        var dependencies = ReadDependencies(dependencyPath, shader.Path);
        if (exitCode != 0 || !File.Exists(reflectionPath))
            return SlangCompilation.Failed(shader, dependencies, FailureText(exitCode, output), Stopwatch.GetElapsedTime(started));

        // The build's steps after slangc, in its order: empty WGSL for a SPIR-V-only shader, the WGSL patch, and
        // the raw reflection copy.
        if (shader.SpirvOnly) File.WriteAllBytes(wgslPath, []);
        string wgsl;
        try
        {
            ShadowDepthTextureWgslPatch.ApplyToFile(wgslPath);
            wgsl = File.ReadAllText(wgslPath);
        }
        catch (InvalidOperationException error)
        {
            return SlangCompilation.Failed(shader, dependencies, error.Message, Stopwatch.GetElapsedTime(started));
        }

        File.Copy(reflectionPath, stem + ".raw-reflection.json", overwrite: true);
        var spirv = Manifest.EmitSpirv || shader.SpirvOnly ? File.ReadAllBytes(spirvPath) : null;
        try
        {
            var program = ShaderProgramLoader.FromCompiled("Shaders." + shader.Name, wgsl, File.ReadAllText(reflectionPath), spirv);
            return new SlangCompilation(shader, program, output, dependencies, Stopwatch.GetElapsedTime(started));
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or System.Text.Json.JsonException)
        {
            return SlangCompilation.Failed(shader, dependencies, $"{shader.Path}: {error.Message}", Stopwatch.GetElapsedTime(started));
        }
    }

    /// <summary>slangc's arguments for <paramref name="shader"/>: those of <c>CompileSlangShaders</c> in
    /// <c>Slang.targets</c>, for the build's three cases, followed by the dependency file's.</summary>
    internal IReadOnlyList<string> Arguments(SlangShaderSource shader, string outputDirectory, string dependencyPath)
    {
        var stem = Path.Combine(Path.GetFullPath(outputDirectory), shader.Name);
        var arguments = new List<string> { Path.GetFullPath(shader.Path) };
        foreach (var include in Manifest.IncludeDirectories)
        {
            arguments.Add("-I");
            arguments.Add(include);
        }

        if (!shader.SpirvOnly) arguments.AddRange(["-target", "wgsl", "-o", stem + ".wgsl"]);
        if (Manifest.EmitSpirv || shader.SpirvOnly) arguments.AddRange(["-target", "spirv", "-fvk-use-entrypoint-name", "-o", stem + ".spv"]);
        arguments.AddRange(["-reflection-json", stem + ".reflection.json", "-depfile", dependencyPath]);
        return arguments;
    }

    private (int ExitCode, string Output) Run(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Manifest.Compiler)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"slangc did not start: '{Manifest.Compiler}'.");
        using var registration = cancellationToken.Register(static state => Stop((Process)state!), process);
        var output = new StringBuilder();
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        output.Append(process.StandardOutput.ReadToEnd());
        process.WaitForExit();
        output.Append(errors.GetAwaiter().GetResult());
        cancellationToken.ThrowIfCancellationRequested();
        return (process.ExitCode, output.ToString());
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It exited before the kill.
        }
    }

    private static string FailureText(int exitCode, string output) =>
        output.Length == 0 ? $"slangc exited with code {exitCode} and wrote no diagnostics." : output.TrimEnd();

    /// <summary>The files a compile read, from slangc's Make-style dependency file: the source first, then what it
    /// included. Just the source when the compile wrote none, as a failed one does not.</summary>
    internal static IReadOnlyList<string> ReadDependencies(string dependencyPath, string source)
    {
        var files = new List<string> { Path.GetFullPath(source) };
        if (!File.Exists(dependencyPath)) return files;
        foreach (var rule in Rules(File.ReadAllText(dependencyPath)))
        {
            foreach (var path in rule.Skip(1))
            {
                var full = Path.GetFullPath(path);
                if (!files.Contains(full)) files.Add(full);
            }
        }

        return files;
    }

    /// <summary>The unescaped words of each rule of a make dependency file, its output first.</summary>
    /// <remarks>Each rule is "&lt;output&gt;: &lt;input&gt; &lt;input&gt;…", its paths escaped as slangc escapes them
    /// (slang-emit-dependency-file.cpp): a backslash before a space, ':', '#', '[', ']' or a backslash, and '$'
    /// doubled. A backslash that ends a line continues the rule on the next.</remarks>
    private static List<List<string>> Rules(string text)
    {
        var rules = new List<List<string>>();
        var words = new List<string>();
        var current = new StringBuilder();
        void EndWord()
        {
            if (current.Length > 0) words.Add(current.ToString());
            current.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '\\' && next is ' ' or ':' or '#' or '[' or ']' or '\\')
            {
                current.Append(next);
                i++;
            }
            else if (c == '\\' && next is '\r' or '\n')
            {
                EndWord();
                if (next == '\r' && i + 2 < text.Length && text[i + 2] == '\n') i++;
                i++;
            }
            else if (c == '$' && next == '$')
            {
                current.Append('$');
                i++;
            }
            else if (c is '\r' or '\n')
            {
                EndWord();
                if (words.Count > 0) rules.Add(words);
                words = [];
            }
            else if (char.IsWhiteSpace(c))
            {
                EndWord();
            }
            else
            {
                current.Append(c);
            }
        }

        EndWord();
        if (words.Count > 0) rules.Add(words);
        return rules;
    }
}

/// <summary>The outcome of one <see cref="SlangCompiler.Compile"/>: the program, or why there is none.</summary>
public sealed class SlangCompilation
{
    internal SlangCompilation(SlangShaderSource shader, ShaderProgramDesc? program, string diagnostics,
        IReadOnlyList<string> dependencies, TimeSpan duration)
    {
        Shader = shader;
        Program = program;
        Diagnostics = diagnostics;
        Dependencies = dependencies;
        Duration = duration;
    }

    internal static SlangCompilation Failed(SlangShaderSource shader, IReadOnlyList<string> dependencies, string diagnostics,
        TimeSpan duration) => new(shader, null, diagnostics, dependencies, duration);

    public SlangShaderSource Shader { get; }

    /// <summary>The compiled program; null when the compile failed.</summary>
    public ShaderProgramDesc? Program { get; }

    public bool Succeeded => Program is not null;

    /// <summary>What the compiler wrote, warnings included; for a failure, its errors with their file and line.</summary>
    public string Diagnostics { get; }

    /// <summary>The source and every file it included, as full paths.</summary>
    public IReadOnlyList<string> Dependencies { get; }

    /// <summary>The compile's wall time, the WGSL patch and loading included.</summary>
    public TimeSpan Duration { get; }
}
