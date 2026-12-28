using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Paradise.Rendering.Pbr;

namespace Paradise.Rendering.ShaderReload.Test;

/// <summary>A surface shader generated and compiled at run time against the build's <c>SlangSurfaceShaders.targets</c>:
/// the same generated files and programs, byte for byte, from the same file.</summary>
public class SlangSurfaceCompilerTests
{
    private static readonly string[] s_outputs = [".wgsl", ".spv", ".reflection.json", ".raw-reflection.json"];
    private static readonly string[] s_programs = ["", .. PbrMaterialVariants.OfSurfaces.Select(static info => info.SurfaceSuffix),
        .. PbrMaterialVariants.OfSurfaces.Where(static info => info.HasDepthProgram).Select(static info => info.SurfaceDepthSuffix), ".depth", ".motion"];
    // What a surface marked Bindless="true" has besides, where the build emits SPIR-V: its record programs.
    private static readonly string[] s_recordPrograms = [PbrMaterialVariants.RecordSuffix,
        .. PbrMaterialVariants.OfSurfaces.Select(static info => info.SurfaceRecordSuffix)];

    /// <summary>The suffixes of the programs the build made of surface <paramref name="name"/>.</summary>
    private static string[] ProgramsOf(string name) =>
        Manifest.FindSurface(name)!.Bindless && Manifest.EmitSpirv ? [.. s_programs, .. s_recordPrograms] : s_programs;
    // A surface is one slangc process a program (the main program, its variants, the depth ones and motion), all at
    // once: about 9 s on a 12-core machine, and GitHub's macOS runner, which runs other tests beside it, did not
    // finish one within a minute. The limit only has to end a watcher that never rests.
    private static readonly TimeSpan s_timeout = TimeSpan.FromMinutes(5);

    private static Assembly Assembly => typeof(SlangSurfaceCompilerTests).Assembly;
    private static SlangShaderManifest Manifest => SlangShaderManifest.ForAssembly(Assembly);

    public static IEnumerable<Func<string>> BuiltSurfaces()
    {
        foreach (var surface in Manifest.Surfaces)
        {
            var name = surface.Name;
            yield return () => name;
        }
    }

    [Test]
    public async Task the_manifest_names_each_surface_shader_and_its_file()
    {
        await Assert.That(Manifest.Surfaces.Select(static surface => surface.Name)).IsEquivalentTo(["emberSurface", "glowSurface", "swellSurface"]);
        await Assert.That(Manifest.Surfaces.Where(static surface => surface.Bindless).Select(static surface => surface.Name)).IsEquivalentTo(["emberSurface"]);
        var glow = Manifest.FindSurface("glowSurface")!;
        await Assert.That(File.Exists(glow.Path)).IsTrue();
        await Assert.That(Path.GetFileName(Path.GetDirectoryName(glow.Path))).IsEqualTo("Surfaces");
        await Assert.That(Manifest.FindSurface("manifestFixture")).IsNull();
        // Its programs are among the shaders, generated where the build writes them.
        await Assert.That(Manifest.Find("glowSurface.depth").Path).IsNotEqualTo(glow.Path);
    }

    [Test]
    [MethodDataSource(nameof(BuiltSurfaces))]
    public async Task generates_the_files_the_build_generated_byte_for_byte(string name)
    {
        var manifest = Manifest;
        using var output = new TemporaryDirectory();
        var generation = new SlangCompiler(manifest).GenerateSurface(manifest.FindSurface(name)!, output.Path);
        var built = Path.GetDirectoryName(manifest.Find(name).Path)!;

        var programs = ProgramsOf(name);
        await Assert.That(generation.Files.Count).IsEqualTo(3 + programs.Length).Because("the programs' sources, the options, the probe and the description");
        await Assert.That(generation.Files.Select(Path.GetFileName)).Contains(name + ".options");
        foreach (var file in generation.Files)
        {
            var expected = Path.Combine(built, Path.GetFileName(file));
            await Assert.That(File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(expected))).IsTrue()
                .Because($"{file} differs from the build's {expected}");
        }

        await Assert.That(generation.Displaces).IsEqualTo(name == "swellSurface");
        await Assert.That((string[])[generation.Main.Name, .. generation.Variants.Values.Concat(generation.DepthVariants.Values).Concat(generation.Records.Values)
                .Select(static variant => variant.Name), generation.Depth.Name, generation.Motion.Name])
            .IsEquivalentTo(programs.Select(suffix => name + suffix));
        // The record programs are SPIR-V alone, as the build's items are, and only they.
        await Assert.That(generation.Records.Values.All(static record => record.SpirvOnly)).IsTrue();
        await Assert.That(generation.Records.Count).IsEqualTo(name == "emberSurface" && manifest.EmitSpirv ? s_recordPrograms.Length : 0);
    }

    [Test]
    [MethodDataSource(nameof(BuiltSurfaces))]
    public async Task compiles_a_surface_into_the_files_the_build_embedded_byte_for_byte(string name)
    {
        var manifest = Manifest;
        using var output = new TemporaryDirectory();
        var compilation = new SlangCompiler(manifest).CompileSurface(manifest.FindSurface(name)!, output.Path);
        await Assert.That(compilation.Succeeded).IsTrue()
            .Because(string.Join("\n", compilation.Programs.Select(static program => program.Diagnostics)));

        var programs = ProgramsOf(name);
        foreach (var program in programs.Select(suffix => name + suffix))
        {
            foreach (var extension in s_outputs)
            {
                var path = Path.Combine(output.Path, program + extension);
                await Assert.That(File.ReadAllBytes(path).AsSpan().SequenceEqual(Embedded($"Shaders.{program}{extension}"))).IsTrue()
                    .Because($"{path} differs from the build's Shaders.{program}{extension}");
            }
        }

        var description = Path.Combine(output.Path, "surface", name + ".surface.json");
        await Assert.That(File.ReadAllBytes(description).AsSpan().SequenceEqual(Embedded($"Shaders.{name}.surface.json"))).IsTrue();
        var shader = compilation.Shader!;
        await Assert.That(shader.Displaces).IsEqualTo(compilation.Displaces);
        await Assert.That((string[])[shader.Main.Name!, .. shader.Variants.Values.Concat(shader.DepthVariants.Values).Concat(shader.Records.Values)
                .Select(static variant => variant.Name!), shader.Depth.Name!, shader.Motion.Name!])
            .IsEquivalentTo(programs.Select(suffix => $"Shaders.{name}{suffix}"));
        // The record programs come under the variants they stand in for, as PbrSurfaceShader.Load gives the build's.
        await Assert.That(shader.Records.Keys).IsEquivalentTo(PbrSurfaceShader.Load(Assembly, "Shaders." + name).Records.Keys);
    }

    [Test]
    public async Task the_probe_finds_the_vertex_hook_an_edit_adds_and_a_file_that_does_not_compile_reports_its_error()
    {
        using var directory = new TemporaryDirectory();
        var surface = Copy(directory, "glowSurface");
        var compiler = new SlangCompiler(Manifest);

        await Assert.That(compiler.GenerateSurface(surface, Path.Combine(directory.Path, "plain")).Displaces).IsFalse();

        File.AppendAllText(surface.Path, "\nvoid displace(inout SurfaceVertex v)\n{\n    v.position.y += 1.0;\n}\n");
        var hooked = compiler.CompileSurface(surface, Path.Combine(directory.Path, "hooked"));
        await Assert.That(hooked.Succeeded).IsTrue();
        await Assert.That(hooked.Displaces).IsTrue();
        await Assert.That(File.ReadAllText(hooked.Depth.Shader.Path)).Contains("#define PARADISE_SURFACE_DISPLACES");

        // As the build does: a file with an error of its own is generated with the hook, and its programs report it.
        File.WriteAllText(surface.Path, File.ReadAllText(surface.Path).Replace("v.position.y += 1.0;", "v.position.y += 1.0", StringComparison.Ordinal));
        var broken = compiler.CompileSurface(surface, Path.Combine(directory.Path, "broken"));
        await Assert.That(broken.Succeeded).IsFalse();
        await Assert.That(broken.Displaces).IsTrue();
        await Assert.That(broken.Shader).IsNull();
        await Assert.That(broken.Main.Diagnostics).Contains("glowSurface.slang");
    }

    /// <summary>A file that names one of the glTF material extensions' fields is generated with the define that declares them,
    /// with a vertex hook or without; one that misspells a field reports it from its programs.</summary>
    [Test]
    [Arguments("glowSurface")]
    [Arguments("swellSurface")]
    public async Task the_probe_finds_the_extension_fields_an_edit_names(string name)
    {
        const string define = "#define PARADISE_PBR_LAYERED_MATERIAL";
        using var directory = new TemporaryDirectory();
        var surface = Copy(directory, name);
        var compiler = new SlangCompiler(Manifest);
        var plain = compiler.GenerateSurface(surface, Path.Combine(directory.Path, "plain"));
        await Assert.That(File.ReadAllText(plain.Main.Path)).DoesNotContain(define);

        var text = File.ReadAllText(surface.Path);
        var body = text.IndexOf('{', text.IndexOf("void surface(", StringComparison.Ordinal)) + 1;
        File.WriteAllText(surface.Path, text.Insert(body, "\n    s.clearcoat = 1.0;"));
        var coated = compiler.CompileSurface(surface, Path.Combine(directory.Path, "coated"));
        await Assert.That(coated.Succeeded).IsTrue()
            .Because(string.Join("\n", coated.Programs.Select(static program => program.Diagnostics)));
        await Assert.That(coated.Displaces).IsEqualTo(plain.Displaces);
        foreach (var program in coated.Programs)
            await Assert.That(File.ReadAllText(program.Shader.Path)).Contains(define);

        File.WriteAllText(surface.Path, text.Insert(body, "\n    s.clearcoatt = 1.0;"));
        var misspelt = compiler.CompileSurface(surface, Path.Combine(directory.Path, "misspelt"));
        await Assert.That(misspelt.Succeeded).IsFalse();
        await Assert.That(misspelt.Main.Diagnostics).Contains("clearcoatt");
    }

    /// <summary>The output under a symbolic link, as a temporary directory is on macOS (<c>/var</c>) and in some
    /// sandboxes (<c>/tmp</c>): slangc names the files it read with the links resolved.</summary>
    [Test]
    public async Task a_surface_depends_on_its_file_and_what_its_programs_include_not_on_what_was_generated()
    {
        using var directory = new TemporaryDirectory();
        var surface = Copy(directory, "glowSurface");
        var output = Linked(directory, "out");
        var compilation = new SlangCompiler(Manifest).CompileSurface(surface, output);

        await Assert.That(compilation.Dependencies[0]).IsEqualTo(Path.GetFullPath(surface.Path));
        var names = compilation.Dependencies.Select(Path.GetFileName).ToArray();
        await Assert.That(names).Contains("surfaceShader.slang");
        await Assert.That(names).Contains("surfaceMain.slang");
        await Assert.That(names).Contains("surfaceDepth.slang");
        await Assert.That(names).Contains("surfaceMotion.slang");
        await Assert.That(compilation.Dependencies.Where(static file => Path.GetFileName(Path.GetDirectoryName(file)) == "surface"))
            .IsEmpty();
    }

    [Test]
    public async Task resolving_links_gives_the_path_slangc_names_a_file_by()
    {
        using var directory = new TemporaryDirectory();
        var linked = Linked(directory, "linked");
        var file = Path.Combine(linked, "nested", "file.slang");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");
        var resolved = SlangCompiler.ResolveLinks(file);

        await Assert.That(File.Exists(resolved)).IsTrue();
        await Assert.That(resolved).EndsWith(Path.Combine("nested", "file.slang"));
        await Assert.That(new FileInfo(Path.GetDirectoryName(Path.GetDirectoryName(resolved))!).LinkTarget).IsNull();
        await Assert.That(SlangCompiler.ResolveLinks(resolved)).IsEqualTo(resolved);
        await Assert.That(SlangCompiler.ResolveLinks(Path.Combine(linked, "missing", "x"))).EndsWith(Path.Combine("missing", "x"));
    }

    [Test]
    public async Task a_watched_surface_compiles_its_programs_again_after_an_edit_and_then_rests()
    {
        using var directory = new TemporaryDirectory();
        var surface = Copy(directory, "glowSurface");
        using var watcher = new ShaderWatcher(new SlangCompiler(Manifest), NullLogger.Instance,
            new ShaderWatcherOptions { Debounce = TimeSpan.FromMilliseconds(50), OutputDirectory = Linked(directory, "out") });
        watcher.Watch(7, surface);
        await Rest(watcher).ConfigureAwait(false);
        var results = new List<ShaderReloadResult>();
        watcher.TakeCompiled(results);
        await Assert.That(results).IsEmpty();

        File.AppendAllText(surface.Path, "\nvoid displace(inout SurfaceVertex v)\n{\n}\n");
        var waited = Stopwatch.StartNew();
        while (results.Count == 0)
        {
            if (waited.Elapsed > s_timeout) throw new TimeoutException("The edited surface never compiled.");
            watcher.TakeCompiled(results);
            await Task.Delay(10).ConfigureAwait(false);
        }

        var result = results.Single();
        await Assert.That(result.Key).IsEqualTo(7);
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.Surface!.Displaces).IsTrue();
        await Assert.That(result.Compilations.Select(static compilation => compilation.Shader.Name))
            .IsEquivalentTo(s_programs.Select(static suffix => "glowSurface" + suffix));

        // The generated sources it rewrote are not what it watches: nothing compiles again.
        await Rest(watcher).ConfigureAwait(false);
        results.Clear();
        watcher.TakeCompiled(results);
        await Assert.That(results).IsEmpty();
    }

    /// <summary>A directory reached through a symbolic link, where the platform lets the test make one; a plain one
    /// otherwise.</summary>
    private static string Linked(TemporaryDirectory directory, string name)
    {
        var target = Path.Combine(directory.Path, name + ".target");
        Directory.CreateDirectory(target);
        var link = Path.Combine(directory.Path, name);
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return link;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Windows without the privilege to make links.
            return target;
        }
    }

    /// <summary>A copy of a built surface's file to edit, in <paramref name="directory"/>.</summary>
    private static SlangSurfaceSource Copy(TemporaryDirectory directory, string name)
    {
        var built = Manifest.FindSurface(name)!;
        var path = Path.Combine(directory.Path, name + ".slang");
        File.Copy(built.Path, path);
        return built with { Path = path };
    }

    /// <summary>Waits until the watcher is idle and stays so past its debounce, so a change it noticed has compiled.</summary>
    private static async Task Rest(ShaderWatcher watcher)
    {
        await Idle(watcher).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        await Idle(watcher).ConfigureAwait(false);
    }

    private static async Task Idle(ShaderWatcher watcher)
    {
        var waited = Stopwatch.StartNew();
        while (watcher.Outstanding > 0)
        {
            if (waited.Elapsed > s_timeout) throw new TimeoutException("The watcher never went idle.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static byte[] Embedded(string resource)
    {
        using var stream = Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The build embedded no {resource}.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
