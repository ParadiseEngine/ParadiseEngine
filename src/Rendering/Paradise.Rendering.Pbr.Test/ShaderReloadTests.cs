using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.ShaderReload;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Shader hot reload end to end (#557): a custom program edited on disk while it draws is compiled again by
/// Paradise.Rendering.ShaderReload with this project's shader manifest and replaces the registered one between
/// frames; what fails to compile or is refused leaves the old program drawing.</summary>
public partial class ShaderReloadTests
{
    private const uint Size = 64;
    private const string Fixture = "reloadFixture";
    private const string NoTint = "static const float3 ReloadTint = float3(0.0, 0.0, 0.0);";
    private static readonly TimeSpan s_compileTimeout = TimeSpan.FromSeconds(120);
    private static readonly ShaderWatcherOptions s_watch = new() { Debounce = TimeSpan.FromMilliseconds(50) };

    private static SlangShaderManifest Manifest => SlangShaderManifest.ForAssembly(typeof(ShaderReloadTests).Assembly);

    private sealed class Capture : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((logLevel, formatter(state, exception)));

        public string[] Errors => [.. Entries.Where(static entry => entry.Level >= LogLevel.Error).Select(static entry => entry.Message)];
    }

    /// <summary>A copy of the fixture's source the test edits, in a directory of its own.</summary>
    private sealed class Workspace : IDisposable
    {
        private readonly string _original;

        private Workspace(string directory, SlangShaderSource shader, string original)
        {
            Directory = directory;
            Shader = shader;
            _original = original;
        }

        public string Directory { get; }
        public SlangShaderSource Shader { get; }

        public static Workspace Create()
        {
            var fixture = Manifest.Find(Fixture);
            var directory = Path.Combine(Path.GetTempPath(), "paradise-reload-test-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(directory);
            var source = Path.Combine(directory, Fixture + ".slang");
            var original = File.ReadAllText(fixture.Path);
            File.WriteAllText(source, original);
            return new Workspace(directory, fixture with { Path = source }, original);
        }

        public void Edit(Func<string, string> change) => File.WriteAllText(Shader.Path, change(_original));

        public void Tint(string tint) => Edit(text => text.Replace(NoTint, $"static const float3 ReloadTint = {tint};", StringComparison.Ordinal));

        public void Dispose()
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No GPU adapter: {error.Message}");
            return null;
        }
    }

    private static PbrScene Scene(PbrRenderer pbr, int materialId)
    {
        var eye = new Vector3(0f, 1.5f, 3f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = eye,
            },
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional,
            Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.5f)),
            Intensity = 1.2f,
        });
        var (vertices, indices) = Procedural.UnitCube();
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]) });
        return scene;
    }

    private static byte[] Render(PbrRenderer pbr, IReadbackRenderer renderer, PbrScene scene, int frames = 3)
    {
        for (var i = 0; i < frames; i++) pbr.RenderFrame(scene);
        return (byte[])renderer.ReadbackColor(out _, out _).Clone();
    }

    /// <summary>Applies what compiled, between frames as a host would, until a program is replaced.</summary>
    private static async Task ApplyOnceReplaced(MaterialProgramReloader reload)
    {
        var waited = Stopwatch.StartNew();
        while (reload.ApplyPending() == 0)
        {
            if (waited.Elapsed > s_compileTimeout) throw new TimeoutException("No program was replaced.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until <paramref name="logged"/> holds, applying what compiled meanwhile, and returns how many
    /// programs that replaced.</summary>
    private static async Task<int> ApplyUntilLogged(MaterialProgramReloader reload, Capture log, Func<string, bool> logged)
    {
        var waited = Stopwatch.StartNew();
        var replaced = 0;
        while (!log.Errors.Any(logged))
        {
            if (waited.Elapsed > s_compileTimeout) throw new TimeoutException("The expected error was never logged.");
            replaced += reload.ApplyPending();
            await Task.Delay(10).ConfigureAwait(false);
        }

        return replaced + reload.ApplyPending();
    }

    private static async Task Idle(MaterialProgramReloader reload)
    {
        var waited = Stopwatch.StartNew();
        while (reload.Outstanding > 0)
        {
            if (waited.Elapsed > s_compileTimeout) throw new TimeoutException("The first compile never finished.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static PbrMaterialDesc Material() => new()
    {
        Name = "reloaded",
        BaseColorFactor = new Vector4(0.6f, 0.5f, 0.4f, 1f),
        RoughnessFactor = 0.4f,
    };

    [Test]
    public async Task a_program_registered_from_files_shows_an_edit_in_the_next_frame_after_its_reload()
    {
        var renderer = Backend();
        if (renderer is null) return;
        using var workspace = Workspace.Create();
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
            var output = Path.Combine(workspace.Directory, "build");
            var built = new SlangCompiler(Manifest).Compile(workspace.Shader, output);
            await Assert.That(built.Succeeded).IsTrue();
            var programId = pbr.RegisterMaterialProgram(ShaderProgramLoader.LoadFiles(output, Fixture));
            var materials = pbr.Materials;
            var materialId = materials.AddMaterial(Material(), default, programId);
            var scene = Scene(pbr, materialId);
            var before = Render(pbr, renderer, scene);

            var log = new Capture();
            using var reload = new MaterialProgramReloader(pbr, Manifest, log, s_watch);
            reload.Watch(programId, workspace.Shader);
            await Idle(reload).ConfigureAwait(false);

            var saved = Stopwatch.GetTimestamp();
            workspace.Tint("float3(0.0, 0.0, 4.0)");
            await ApplyOnceReplaced(reload).ConfigureAwait(false);
            var next = Render(pbr, renderer, scene, frames: 1);
            var latency = Stopwatch.GetElapsedTime(saved);
            Console.WriteLine($"Save to new image on {Describe(renderer)}: {latency.TotalMilliseconds:F0} ms " +
                $"({string.Join("; ", log.Entries.Select(static entry => entry.Message).Where(static message => message.Contains(" ms", StringComparison.Ordinal)))})");

            await Assert.That(next.AsSpan().SequenceEqual(before)).IsFalse();
            await Assert.That(ReferenceEquals(pbr.Materials, materials)).IsTrue();
            await Assert.That(materials.GetProgramId(materialId)).IsEqualTo(programId);
            await Assert.That(pbr.CustomProgramCountForTest).IsEqualTo(1);
            await Assert.That(log.Errors).IsEmpty();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task a_syntax_error_keeps_the_image_and_logs_its_file_and_line_and_fixing_the_file_recovers()
    {
        var renderer = Backend();
        if (renderer is null) return;
        using var workspace = Workspace.Create();
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
            var programId = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(ShaderReloadTests).Assembly, "Shaders." + Fixture));
            var scene = Scene(pbr, pbr.Materials.AddMaterial(Material(), default, programId));
            var before = Render(pbr, renderer, scene);
            var log = new Capture();
            using var reload = new MaterialProgramReloader(pbr, Manifest, log, s_watch);
            reload.Watch(programId, workspace.Shader);
            await Idle(reload).ConfigureAwait(false);

            const string Statement = "surface.emissive += ReloadTint;";
            workspace.Edit(text => text.Replace(Statement, "surface.emissive += ReloadTint", StringComparison.Ordinal));
            var located = new Regex(Regex.Escape(Fixture + ".slang") + @"(:\d+|\(\d+)");
            var replaced = await ApplyUntilLogged(reload, log, message => located.IsMatch(message)).ConfigureAwait(false);
            await Assert.That(replaced).IsEqualTo(0);
            await Assert.That(Render(pbr, renderer, scene).AsSpan().SequenceEqual(before)).IsTrue();

            workspace.Tint("float3(0.0, 0.0, 4.0)");
            await ApplyOnceReplaced(reload).ConfigureAwait(false);
            await Assert.That(Render(pbr, renderer, scene).AsSpan().SequenceEqual(before)).IsFalse();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    [Arguments("[[vk::binding(7, 2)]] Texture2D<float4> reloadExtra;", "group 2 binding 7")]
    [Arguments("[[vk::binding(20, 1)]] Texture2D<float4> reloadExtra;", "group 1 binding 20")]
    public async Task an_edit_that_changes_the_layout_is_refused_naming_the_binding_and_the_old_program_keeps_drawing(
        string declaration, string named)
    {
        var renderer = Backend();
        if (renderer is null) return;
        using var workspace = Workspace.Create();
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
            var programId = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(ShaderReloadTests).Assembly, "Shaders." + Fixture));
            var scene = Scene(pbr, pbr.Materials.AddMaterial(Material(), default, programId));
            var before = Render(pbr, renderer, scene);
            var log = new Capture();
            using var reload = new MaterialProgramReloader(pbr, Manifest, log, s_watch);
            reload.Watch(programId, workspace.Shader);
            await Idle(reload).ConfigureAwait(false);

            // Read, so slangc reflects it, and multiplied away, so a program that were let through would draw the same.
            workspace.Edit(text => text
                .Replace(NoTint, NoTint + "\n" + declaration, StringComparison.Ordinal)
                .Replace("surface.emissive += ReloadTint;",
                    "surface.emissive += ReloadTint + reloadExtra.Load(int3(0, 0, 0)).rgb * 0.0;", StringComparison.Ordinal));
            var replaced = await ApplyUntilLogged(reload, log, message => message.Contains(named, StringComparison.Ordinal)).ConfigureAwait(false);
            await Assert.That(replaced).IsEqualTo(0);
            await Assert.That(Render(pbr, renderer, scene).AsSpan().SequenceEqual(before)).IsTrue();

            workspace.Tint("float3(0.0, 0.0, 4.0)");
            await ApplyOnceReplaced(reload).ConfigureAwait(false);
            await Assert.That(Render(pbr, renderer, scene).AsSpan().SequenceEqual(before)).IsFalse();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task repeated_reloads_leave_the_backend_holding_what_the_first_did()
    {
        var renderer = Backend();
        if (renderer is null) return;
        using var workspace = Workspace.Create();
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
            var compiler = new SlangCompiler(Manifest);
            ShaderProgramDesc Variant(int index)
            {
                workspace.Tint($"float3(0.0, 0.0, {index}.0)");
                var compilation = compiler.Compile(workspace.Shader, Path.Combine(workspace.Directory, $"variant{index}"));
                return compilation.Program ?? throw new InvalidOperationException(compilation.Diagnostics);
            }

            var variants = Enumerable.Range(1, 5).Select(Variant).ToArray();
            var programId = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(ShaderReloadTests).Assembly, "Shaders." + Fixture));
            var scene = Scene(pbr, pbr.Materials.AddMaterial(Material(), default, programId));
            Render(pbr, renderer, scene);

            pbr.ReloadMaterialProgram(programId, variants[0]);
            Render(pbr, renderer, scene);
            var first = Residency(renderer);
            var pipelines = pbr.PipelineVariantCountForTest;
            foreach (var variant in variants.Skip(1))
            {
                pbr.ReloadMaterialProgram(programId, variant);
                Render(pbr, renderer, scene);
            }

            await Assert.That(Residency(renderer)).IsEqualTo(first);
            await Assert.That(pbr.PipelineVariantCountForTest).IsEqualTo(pipelines);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task only_a_registered_program_can_be_reloaded()
    {
        var renderer = Backend();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
            var program = ShaderProgramLoader.Load(typeof(ShaderReloadTests).Assembly, "Shaders." + Fixture);
            await Assert.That(() => pbr.ReloadMaterialProgram(1, program)).Throws<ArgumentException>();
            var programId = pbr.RegisterMaterialProgram(program);
            pbr.ReloadMaterialProgram(programId, program);
            await Assert.That(pbr.ReleaseMaterialProgram(programId)).IsTrue();
            await Assert.That(() => pbr.ReloadMaterialProgram(programId, program)).Throws<ArgumentException>();
            await Assert.That(() => pbr.ReloadMaterialProgram(0, program)).Throws<ArgumentException>();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    private static string Describe(IReadbackRenderer renderer) => renderer switch
    {
        WebGpuRenderer webGpu when webGpu.NativeDevice.GetAdapterInfo(out var adapter) == Paradise.WebGPU.Status.Success =>
            $"Dawn ({adapter.BackendType}, {adapter.Device} {adapter.Description})",
        VulkanRenderer vulkan => $"Vulkan ({vulkan.DeviceName})",
        _ => renderer.GetType().Name,
    };

    [Test]
    public async Task a_replacement_whose_own_buffer_lays_its_fields_out_otherwise_is_refused()
    {
        var renderer = Backend();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
            var program = ShaderProgramLoader.Load(typeof(ShaderReloadTests).Assembly, "Shaders.cutoutFixture");
            var programId = pbr.RegisterMaterialProgram(program, new MaterialProgramOptions { InstancedVertexEntryPoint = "vertexMainInstanced" });
            // Same binding, same size: only the field moved, which the layout alone cannot tell.
            var moved = program with
            {
                UniformBlocks = [.. program.UniformBlocks.Select(static block => block.Group == 2 && block.Binding == 7
                    ? block with { Fields = [.. block.Fields.Select(static field => field with { Name = "shade" })] }
                    : block)],
            };

            await Assert.That(() => pbr.ReloadMaterialProgram(programId, moved)).Throws<InvalidOperationException>()
                .WithMessageContaining("group 2 binding 7");
            pbr.ReloadMaterialProgram(programId, program);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>The native pipelines and shader modules the backend holds, from its residency counters for tests.</summary>
    internal static (int Pipelines, int ShaderModules) Residency(IReadbackRenderer renderer) => renderer switch
    {
        WebGpuRenderer webGpu => (Count(webGpu, "PipelineCacheCountForTest"),
            Count(Member(webGpu, "DeviceForTest"), "ShaderCacheCount")),
        VulkanRenderer vulkan => (Count(vulkan, "PipelineCacheCountForTest"), Count(vulkan, "ShaderModuleCountForTest")),
        _ => throw new NotSupportedException(renderer.GetType().Name),
    };

    private static int Count(object owner, string name) => (int)Member(owner, name);

    // The counters are internal to the backends, which do not expose their internals to this suite.
    private static object Member(object owner, string name) =>
        owner.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner)
        ?? throw new MissingMemberException(owner.GetType().Name, name);
}
