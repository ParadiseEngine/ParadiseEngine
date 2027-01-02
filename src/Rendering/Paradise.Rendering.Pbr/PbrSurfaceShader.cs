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
    /// <summary>Whether the file defines the <c>reproject</c> hook, as the build found: every material of the surface then says something
    /// of its past (<see cref="PbrHistory"/>).</summary>
    public bool Reprojects { get; init; }

    /// <summary><see cref="Main"/> compiled as each of <see cref="PbrMaterialVariants.OfSurfaces"/>, which draws the surface's materials
    /// that need it.</summary>
    /// <remarks>A variant the surface was built without is absent, and its materials draw through another or <see cref="Main"/>.</remarks>
    public IReadOnlyDictionary<PbrMaterialVariant, ShaderProgramDesc> Variants { get; init; } =
        new Dictionary<PbrMaterialVariant, ShaderProgramDesc>();

    /// <summary><see cref="Depth"/> compiled as each variant that <see cref="PbrMaterialVariantInfo.HasDepthProgram"/>: it draws
    /// the depth and shadows of a masked material whose features move its textures.</summary>
    /// <remarks>Without it such a material is cut out in those passes where it would be without the feature.</remarks>
    public IReadOnlyDictionary<PbrMaterialVariant, ShaderProgramDesc> DepthVariants { get; init; } =
        new Dictionary<PbrMaterialVariant, ShaderProgramDesc>();

    /// <summary>The main program and its <see cref="Variants"/> compiled to read a material from its record, which the
    /// GPU-driven path draws through where the backend has bindless tables, so that one multi-draw spans the surface's
    /// materials; <see cref="PbrMaterialVariant.Base"/> names the main program's.</summary>
    /// <remarks>Built for a <c>SlangSurfaceShader</c> item marked <c>Bindless="true"</c>, whose file reads the material through
    /// the accessors (<c>materialUniforms()</c>, <c>materialTexture(...)</c>). Without them its materials keep their bind
    /// groups.</remarks>
    public IReadOnlyDictionary<PbrMaterialVariant, ShaderProgramDesc> Records { get; init; } =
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
        bool displaces, reprojects;
        using (var document = JsonDocument.Parse(manifest))
        {
            displaces = document.RootElement.GetProperty("displaces").GetBoolean();
            reprojects = document.RootElement.TryGetProperty("reprojects", out var hook) && hook.GetBoolean();
        }
        bool Embeds(string suffix) => assembly.GetManifestResourceInfo(logicalNamePrefix + suffix + ".reflection.json") is not null;
        var records = PbrMaterialVariants.OfSurfaces
            .Where(info => Embeds(info.SurfaceRecordSuffix))
            .ToDictionary(static info => info.Variant, info => ShaderProgramLoader.Load(assembly, logicalNamePrefix + info.SurfaceRecordSuffix));
        if (Embeds(PbrMaterialVariants.RecordSuffix))
            records.Add(PbrMaterialVariant.Base, ShaderProgramLoader.Load(assembly, logicalNamePrefix + PbrMaterialVariants.RecordSuffix));
        return new PbrSurfaceShader(
            ShaderProgramLoader.Load(assembly, logicalNamePrefix),
            ShaderProgramLoader.Load(assembly, logicalNamePrefix + ".depth"),
            ShaderProgramLoader.Load(assembly, logicalNamePrefix + ".motion"),
            displaces)
        {
            Reprojects = reprojects,
            Variants = PbrMaterialVariants.OfSurfaces
                .Where(info => Embeds(info.SurfaceSuffix))
                .ToDictionary(static info => info.Variant, info => ShaderProgramLoader.Load(assembly, logicalNamePrefix + info.SurfaceSuffix)),
            DepthVariants = PbrMaterialVariants.OfSurfaces
                .Where(info => info.HasDepthProgram && Embeds(info.SurfaceDepthSuffix))
                .ToDictionary(static info => info.Variant, info => ShaderProgramLoader.Load(assembly, logicalNamePrefix + info.SurfaceDepthSuffix)),
            Records = records,
        };
    }
}
