using Paradise.Features;

namespace Paradise.Rendering.Sdf;

/// <summary>Declares the stable feature names and defaults used by engine configuration.</summary>
/// <remarks>Names are serialized contracts, distinct from the PBR renderer's so one process can
/// configure both paths through a shared switchboard.</remarks>
public static class SdfFeatures
{
    public static FeatureDefinition ParallelMargins { get; } = new(
        "rendering.sdfParallelMargins", false,
        "Find the blend margins of a moving scene's shapes on several threads: from 16,384 shapes when the whole scene is packed again, and for many moved shapes. The margins, and so the frame, are the same either way; on, a scene that moves whole or in large part takes less CPU time on the render thread, as far as free cores allow. Off, they are found on the render thread alone.");

    public static FeatureDefinition Gi { get; } = new(
        "rendering.sdfGi", true,
        "Light the SDF scene's ambient term from irradiance probes traced through the field, where the scene enables them. Off, ambient light is the sky's alone.");

    public static FeatureDefinition Cone { get; } = new(
        "rendering.sdfCone", true,
        "Start the eye rays of a grid scene (many shapes, or instances) where a coarse pass, one beam per 8x8 pixels, proves the field clear. Faster where rays travel far; no surface is skipped, but hit points land elsewhere within the hit threshold, which shifts a few silhouette pixels, and rays reach farther within their step budget. Off, every ray marches from the eye.");

    public static FeatureDefinition ShadowMask { get; } = new(
        "rendering.sdfShadowMask", true,
        "March the SDF scene's soft shadows and ambient occlusion at the resolution its tracing asks for (half by default), from where a pass of their own found the eye rays' surfaces, and blend them up for every pixel whose surface agrees with the texels around it; elsewhere, at silhouettes and creases, a pixel marches its own. Runs for scenes of at least 8 shapes, or that the grid serves, with one to three shadowed lights, where it is faster; penumbrae and occlusion come out a little softer. Off, every pixel marches its own.");

    public static FeatureDefinition Scene { get; } = new(
        "rendering.sdfScene", true,
        "Sphere-trace the SDF scene into HDR color and depth. Off, nothing is traced and the frame is black.");

    public static FeatureDefinition Temporal { get; } = new(
        "rendering.sdfTemporal", true,
        "Accumulate jittered SDF frames into an anti-aliased history before bloom, where the scene enables it.");

    public static FeatureDefinition Bloom { get; } = new(
        "rendering.sdfBloom", true,
        "Add a glow around the SDF scene's bright pixels, where the scene enables it.");

    public static FeatureDefinition Composite { get; } = new(
        "rendering.sdfComposite", true,
        "Tonemap the SDF scene onto the backbuffer. Off, the frame is never presented.");

    public static FeatureDefinition Fxaa { get; } = new(
        "rendering.sdfFxaa", true,
        "Anti-alias the tonemapped SDF frame, where the scene enables it.");

    /// <summary>All of them, in frame order, for a listing that constructs no renderer.</summary>
    public static IReadOnlyList<FeatureDefinition> All { get; } = [ParallelMargins, Gi, Cone, ShadowMask, Scene, Temporal, Bloom, Composite, Fxaa];

    /// <summary>Declares every built-in into <paramref name="switches"/>.</summary>
    public static void DeclareAll(FeatureSwitches switches)
    {
        ArgumentNullException.ThrowIfNull(switches);
        foreach (var definition in All) switches.Declare(definition);
    }
}

/// <summary>Where each built-in feature sets up, spaced so a game can land between them.</summary>
/// <remarks>This is dependency order: a feature that reads another's blackboard result comes
/// after it. Where a pass lands in the frame is its <see cref="Graph.RenderPassEvent"/>.</remarks>
public static class SdfFeatureOrder
{
    public const int ParallelMargins = 10;
    public const int Gi = 50;
    public const int Cone = 90;
    public const int ShadowMask = 95;
    public const int Scene = 100;
    public const int Temporal = 600;
    public const int Bloom = 700;
    public const int Composite = 900;
    public const int Fxaa = 950;
}

/// <summary>The names the SDF features declare their targets under.</summary>
public static class SdfTargets
{
    public const TextureFormat HdrFormat = TextureFormat.Rgba16Float;
    public const TextureFormat DepthFormat = TextureFormat.Depth32Float;

    /// <summary>Linear HDR output of the scene pass.</summary>
    public const string Hdr = "SdfHdrScene";

    /// <summary>Device depth of the traced surface, 1 where a ray reached the sky.</summary>
    /// <remarks>A host raster pass that loads this as its depth attachment composes geometry
    /// with the traced scene.</remarks>
    public const string Depth = "SdfDepth";

    public const TextureFormat ConeFormat = TextureFormat.R32Float;

    /// <summary>How far along its eye ray each pixel of an 8x8 tile may start, a texel per tile.
    /// Declared only in frames the cone prepass runs in.</summary>
    public const string ConeStarts = "SdfConeStarts";

    public const TextureFormat EyeDepthFormat = TextureFormat.R32Float;

    /// <summary>How far along its eye ray each pixel hit, -1 where it reached the sky. Declared only
    /// in frames the shadow mask runs in, whose mask and scene pass read it instead of marching.</summary>
    public const string EyeDepth = "SdfEyeDepth";

    public const TextureFormat MaskTermsFormat = TextureFormat.Rgba16Float;
    public const TextureFormat MaskPointsFormat = TextureFormat.Rgba16Float;
    public const TextureFormat MaskNormalsFormat = TextureFormat.Rgba16Float;

    /// <summary>The shadow mask, at the resolution the scene's tracing asks for: the shadows of the
    /// first three shadowed lights in rgb and the ambient occlusion in alpha, negative where the
    /// texel's surface needs none. Declared only in frames the shadow mask pass runs in, as are
    /// <see cref="MaskPoints"/> and <see cref="MaskNormals"/>.</summary>
    public const string MaskTerms = "SdfMaskTerms";

    /// <summary>Where each texel of the shadow mask's surface lies in rgb, from the camera, and 1 in
    /// alpha; 0 where its ray reached the sky.</summary>
    public const string MaskPoints = "SdfMaskPoints";

    /// <summary>The normal of each texel of the shadow mask's surface, octahedrally packed in rg.</summary>
    public const string MaskNormals = "SdfMaskNormals";

    public const TextureFormat FallbackSlotsFormat = TextureFormat.R32Float;

    /// <summary>Which pixels of a grid scene's masked scene pass the fallback pass shades again, each
    /// by its slot in the fallback list plus one, 0 for the rest: the pixels whose surface needs a
    /// shadow or the occlusion the shadow mask does not give, at silhouettes and creases. Declared
    /// only in frames the fallback pass runs in.</summary>
    public const string FallbackSlots = "SdfFallbackSlots";

    /// <summary>What the fallback pass shaded for each pixel in its list, in <see cref="HdrFormat"/>: the
    /// color, and in frames with probes the two ambient targets after it, a texel each in list order,
    /// 2048 to a row. Declared only in frames the fallback pass runs in.</summary>
    public const string FallbackResults = "SdfFallbackResults";

    public const TextureFormat AmbientFormat = TextureFormat.Rgba16Float;

    /// <summary>How much of the ambient irradiance each traced surface reflects, through ambient
    /// occlusion and fog, in rgb, and the first coordinate of its octahedrally packed normal in
    /// alpha. Declared only in frames with probes and no reflections, whose ambient pass reads it.</summary>
    public const string AmbientIrradiance = "SdfAmbientIrradiance";

    /// <summary>How much of what the mirror direction shows each traced surface reflects, through
    /// ambient occlusion and fog, in rgb, and the second coordinate of its packed normal in alpha.
    /// Declared with <see cref="AmbientIrradiance"/>.</summary>
    public const string AmbientSharp = "SdfAmbientSharp";

    public const TextureFormat ProbeFormat = TextureFormat.Rgba16Float;

    /// <summary>This frame's probe rays: a texel per ray, a row per probe, validity in alpha.</summary>
    public const string ProbeRays = "SdfProbeRays";

    /// <summary>How far each of this frame's probe rays went before it hit, in r, laid out as
    /// <see cref="ProbeRays"/>; 6e4 where it hit nothing, which the distance atlas keeps as open
    /// past every lookup rather than as the ray's reach.</summary>
    public const string ProbeRayDistances = "SdfProbeRayDistances";

    /// <summary>The two probe atlases, written in turn so each frame reads the one before it.</summary>
    public static IReadOnlyList<string> Probes { get; } = ["SdfProbesA", "SdfProbesB"];

    /// <summary>The two atlases of the probes' distances to the surfaces around them, which weigh a
    /// probe's light by whether it sees the point it lights, written in turn as <see cref="Probes"/> are.
    /// Updated only while <see cref="SdfGi.Visibility"/> is on.</summary>
    public static IReadOnlyList<string> ProbeDistances { get; } = ["SdfProbeDistancesA", "SdfProbeDistancesB"];

    /// <summary>The temporal resolve's two HDR histories, written in turn so each frame reads the
    /// one before it. The one written this frame is also the frame's <see cref="SdfResults.SceneColor"/>
    /// from the resolve on: a later effect that changes the scene color writes a target of its own.</summary>
    public static IReadOnlyList<string> TemporalHistory { get; } = ["SdfTemporalA", "SdfTemporalB"];

    /// <summary>The most levels the bloom chain declares; fewer at small frame sizes.</summary>
    public const int BloomLevels = 6;

    /// <summary>The bloom chain, from the half-resolution base downward.</summary>
    public static IReadOnlyList<string> Bloom { get; } =
        ["SdfBloom0", "SdfBloom1", "SdfBloom2", "SdfBloom3", "SdfBloom4", "SdfBloom5"];

    /// <summary>The tonemapped frame before presentation, linear, in <see cref="HdrFormat"/>.
    /// Declared only in frames a feature asks for it.</summary>
    public const string DisplayColor = "SdfDisplayColor";
}

/// <summary>Names under which the SDF features publish a frame's results on the
/// <see cref="Graph.FrameBlackboard"/>; a name is absent when its producer did not run.</summary>
public static class SdfResults
{
    /// <summary>The current linear HDR stage, advanced by host effects before tonemapping.</summary>
    public const string SceneColor = "Sdf.SceneColor";

    /// <summary>Where this frame's eye rays may start (<see cref="SdfTargets.ConeStarts"/>), published
    /// by the cone prepass in the frames it runs, which the scene pass then reads.</summary>
    public const string ConeStarts = "Sdf.ConeStarts";

    /// <summary>The shadow mask (<see cref="SdfTargets.MaskTerms"/>), published by the shadow mask
    /// pass in the frames it runs, which the scene pass then reads with
    /// <see cref="MaskPoints"/> and <see cref="MaskNormals"/>.</summary>
    public const string MaskTerms = "Sdf.MaskTerms";

    /// <summary>How far each pixel's eye ray went (<see cref="SdfTargets.EyeDepth"/>), published
    /// with the shadow mask.</summary>
    public const string EyeDepth = "Sdf.EyeDepth";

    /// <summary>The shadow mask's surface points (<see cref="SdfTargets.MaskPoints"/>).</summary>
    public const string MaskPoints = "Sdf.MaskPoints";

    /// <summary>The shadow mask's surface normals (<see cref="SdfTargets.MaskNormals"/>).</summary>
    public const string MaskNormals = "Sdf.MaskNormals";

    /// <summary>The probe atlas this frame updated, for passes that light from it.</summary>
    public const string Probes = "Sdf.Probes";

    /// <summary>The probe distance atlas this frame updated, published with <see cref="Probes"/>
    /// while <see cref="SdfGi.Visibility"/> is on.</summary>
    public const string ProbeDistances = "Sdf.ProbeDistances";

    /// <summary>The bloom to add to the scene, at half resolution.</summary>
    public const string Bloom = "Sdf.Bloom";

    /// <summary>The tonemapped, display-linear frame an effect resolves and presents.</summary>
    public const string DisplayColor = "Sdf.DisplayColor";
}
