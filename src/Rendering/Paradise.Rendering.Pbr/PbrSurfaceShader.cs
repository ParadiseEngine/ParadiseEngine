using System.Reflection;
using System.Text.Json;

namespace Paradise.Rendering.Pbr;

/// <summary>The programs a <c>SlangSurfaceShader</c> item compiles one surface shader into, for
/// <see cref="PbrRenderer.RegisterSurfaceShader"/>.</summary>
/// <remarks>A surface shader is one Slang file over <c>Common/surfaceShader.slang</c> that defines the
/// surface and, optionally, a vertex hook; the build generates every pass's program from it.</remarks>
/// <param name="Main">The main pass: one draw, instanced and skinned entries, masked and unmasked fragments.</param>
/// <param name="Depth">The depth + normal prepass and the shadow casters of draws that displace or are cut out.</param>
/// <param name="Motion">The motion vectors of a displacing surface's draws.</param>
/// <param name="Displaces">Whether the file defines the vertex hook, as the build found.</param>
public sealed record PbrSurfaceShader(ShaderProgramDesc Main, ShaderProgramDesc Depth, ShaderProgramDesc Motion, bool Displaces)
{
    /// <summary><see cref="Main"/> compiled as each of <see cref="PbrMaterialVariants.OfSurfaces"/>, which draws the surface's materials
    /// that need it.</summary>
    /// <remarks>A variant the surface was built without is absent, and its materials draw through another or <see cref="Main"/>.</remarks>
    public IReadOnlyDictionary<PbrMaterialVariant, ShaderProgramDesc> Variants { get; init; } =
        new Dictionary<PbrMaterialVariant, ShaderProgramDesc>();

    /// <summary>Loads the programs the build embedded under <paramref name="logicalNamePrefix"/>, such as
    /// <c>Shaders.water</c> for a surface file named <c>water.slang</c>.</summary>
    public static PbrSurfaceShader Load(Assembly assembly, string logicalNamePrefix)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrEmpty(logicalNamePrefix);
        var manifestName = logicalNamePrefix + ".surface.json";
        using var manifest = assembly.GetManifestResourceStream(manifestName)
            ?? throw new InvalidOperationException(
                $"'{assembly.GetName().Name}' embeds no surface shader '{logicalNamePrefix}' ({manifestName}); " +
                "list the file as a SlangSurfaceShader item.");
        bool displaces;
        using (var document = JsonDocument.Parse(manifest))
            displaces = document.RootElement.GetProperty("displaces").GetBoolean();
        return new PbrSurfaceShader(
            ShaderProgramLoader.Load(assembly, logicalNamePrefix),
            ShaderProgramLoader.Load(assembly, logicalNamePrefix + ".depth"),
            ShaderProgramLoader.Load(assembly, logicalNamePrefix + ".motion"),
            displaces)
        {
            Variants = PbrMaterialVariants.OfSurfaces
                .Where(info => assembly.GetManifestResourceInfo(logicalNamePrefix + info.SurfaceSuffix + ".reflection.json") is not null)
                .ToDictionary(static info => info.Variant, info => ShaderProgramLoader.Load(assembly, logicalNamePrefix + info.SurfaceSuffix)),
        };
    }
}
