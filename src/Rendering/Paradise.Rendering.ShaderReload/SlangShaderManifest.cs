using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Paradise.Rendering.ShaderReload;

/// <summary>What a project's build compiled its shaders with: the manifest <c>Slang.targets</c> writes beside its
/// outputs.</summary>
/// <remarks>The build writes it to <c>obj/…/shaders/slang-shaders.json</c> and, outside Release, copies it to the
/// output directory as <c>&lt;assembly&gt;.slang-shaders.json</c>, where projects that reference the assembly find it
/// too. Its paths are the build machine's.</remarks>
/// <param name="Compiler">The pinned slangc the build ran.</param>
/// <param name="EmitSpirv">Whether the build emitted SPIR-V beside WGSL (<c>SlangEmitSpirv</c>).</param>
/// <param name="IncludeDirectories">The <c>-I</c> search paths, in the build's order.</param>
/// <param name="Shaders">Every compiled shader, the programs generated from <see cref="Surfaces"/> included.</param>
public sealed record SlangShaderManifest(
    string Compiler,
    bool EmitSpirv,
    IReadOnlyList<string> IncludeDirectories,
    IReadOnlyList<SlangShaderSource> Shaders)
{
    /// <summary>What the output-directory copy's file name adds to the assembly name.</summary>
    public const string FileSuffix = ".slang-shaders.json";

    /// <summary>Where the build wrote its compiled outputs; null when the manifest does not say.</summary>
    public string? OutputDirectory { get; init; }

    /// <summary>The surface shaders (<c>SlangSurfaceShader</c> items) whose programs the build generated.</summary>
    public IReadOnlyList<SlangSurfaceSource> Surfaces { get; init; } = [];

    /// <summary>Reads a manifest the build wrote.</summary>
    public static SlangShaderManifest Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var stream = File.OpenRead(path);
        var document = JsonSerializer.Deserialize(stream, ManifestJsonContext.Default.ManifestDocument)
            ?? throw new InvalidDataException($"Shader manifest '{path}' is empty.");
        if (string.IsNullOrEmpty(document.Compiler) || document.Shaders is null)
            throw new InvalidDataException($"Shader manifest '{path}' names no compiler or no shaders.");
        var shaders = new SlangShaderSource[document.Shaders.Length];
        for (var i = 0; i < shaders.Length; i++)
        {
            var shader = document.Shaders[i];
            if (string.IsNullOrEmpty(shader.Name) || string.IsNullOrEmpty(shader.Source))
                throw new InvalidDataException($"Shader manifest '{path}' has a shader with no name or source.");
            shaders[i] = new SlangShaderSource(shader.Name, shader.Source, shader.SpirvOnly);
        }

        var surfaces = new SlangSurfaceSource[document.Surfaces?.Length ?? 0];
        for (var i = 0; i < surfaces.Length; i++)
        {
            var surface = document.Surfaces![i];
            if (string.IsNullOrEmpty(surface.Name) || string.IsNullOrEmpty(surface.Source))
                throw new InvalidDataException($"Shader manifest '{path}' has a surface shader with no name or source.");
            surfaces[i] = new SlangSurfaceSource(surface.Name, surface.Source) { Bindless = surface.Bindless };
        }

        return new SlangShaderManifest(document.Compiler, document.EmitSpirv, document.IncludeDirectories ?? [], shaders)
        {
            OutputDirectory = document.OutputDirectory,
            Surfaces = surfaces,
        };
    }

    /// <summary>Reads the manifest the build copied to the application's directory for <paramref name="assembly"/>,
    /// the assembly whose shaders it compiled.</summary>
    /// <exception cref="FileNotFoundException">The build copied none: a Release build, or an assembly with no
    /// shaders.</exception>
    public static SlangShaderManifest ForAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var path = Path.Combine(AppContext.BaseDirectory, assembly.GetName().Name + FileSuffix);
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"No shader manifest for '{assembly.GetName().Name}' beside the application. The build copies one outside " +
                "Release (SlangShaderManifestToOutput).", path);
        return Load(path);
    }

    /// <summary>The shader the build compiled as <paramref name="name"/>, its file name without extension: the
    /// <c>Shaders.&lt;name&gt;</c> its resources are embedded under.</summary>
    public SlangShaderSource Find(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (var shader in Shaders)
        {
            if (string.Equals(shader.Name, name, StringComparison.Ordinal)) return shader;
        }

        throw new ArgumentException(
            $"The build compiled no shader '{name}'. It compiled: {string.Join(", ", Shaders.Select(static shader => shader.Name))}.",
            nameof(name));
    }

    /// <summary>The surface shader the build generated <c>Shaders.&lt;name&gt;</c>'s programs from, or null when
    /// <paramref name="name"/> is no surface shader's.</summary>
    public SlangSurfaceSource? FindSurface(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (var surface in Surfaces)
        {
            if (string.Equals(surface.Name, name, StringComparison.Ordinal)) return surface;
        }

        return null;
    }
}

/// <summary>One shader the build compiled.</summary>
/// <param name="Name">Its file name without extension, which names its outputs and resources.</param>
/// <param name="Path">Its source file.</param>
/// <param name="SpirvOnly">Whether it compiles to SPIR-V alone, with empty WGSL.</param>
public sealed record SlangShaderSource(string Name, string Path, bool SpirvOnly = false);

/// <summary>One surface shader the build generated programs from (<c>SlangSurfaceShaders.targets</c>).</summary>
/// <param name="Name">Its file name without extension: its programs are <c>Shaders.&lt;name&gt;</c>, one with each variant's suffix (<c>.extended</c>), <c>.depth</c> and
/// <c>.motion</c>.</param>
/// <param name="Path">The game's file, which defines the surface and, optionally, the vertex hook.</param>
public sealed record SlangSurfaceSource(string Name, string Path)
{
    /// <summary>Whether its item says <c>Bindless="true"</c>: where the build emits SPIR-V, its record programs are generated
    /// too, <c>Shaders.&lt;name&gt;.bindless</c> and one for each variant.</summary>
    public bool Bindless { get; init; }
}

internal sealed class ManifestDocument
{
    public string? Compiler { get; set; }
    public bool EmitSpirv { get; set; }
    public string? OutputDirectory { get; set; }
    public string[]? IncludeDirectories { get; set; }
    public ManifestShader[]? Shaders { get; set; }
    public ManifestSurface[]? Surfaces { get; set; }
}

internal sealed class ManifestSurface
{
    public string? Name { get; set; }
    public string? Source { get; set; }
    public bool Bindless { get; set; }
}

internal sealed class ManifestShader
{
    public string? Name { get; set; }
    public string? Source { get; set; }
    public bool SpirvOnly { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ManifestDocument))]
internal sealed partial class ManifestJsonContext : JsonSerializerContext;
