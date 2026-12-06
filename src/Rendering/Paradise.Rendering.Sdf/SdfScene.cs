using System.Numerics;

namespace Paradise.Rendering.Sdf;

/// <summary>The analytic primitive a shape evaluates in its local space.</summary>
/// <remarks>Values are a shader contract: <c>Common/sdf.slang</c> selects on the same numbers.</remarks>
public enum SdfShapeKind : byte
{
    /// <summary>Size.X is the radius.</summary>
    Sphere = 0,

    /// <summary>Size.XYZ are the half extents, Size.W the corner radius taken out of them.</summary>
    Box = 1,

    /// <summary>Size.X is the radius, Size.Y the half length of the core segment along local Y.</summary>
    Capsule = 2,

    /// <summary>Size.X is the radius, Size.Y the half height along local Y, Size.W the edge radius.</summary>
    Cylinder = 3,

    /// <summary>Size.X is the ring radius, Size.Y the tube radius, around local Y.</summary>
    Torus = 4,

    /// <summary>The half space below the local XZ plane; its surface normal is local +Y.</summary>
    Plane = 5,

    /// <summary>Two spheres along local Y joined along their common tangents: Size.X the radius of
    /// the one at −Size.Z, Size.Y of the one at +Size.Z. The radii differ by less than 2·Size.Z.</summary>
    RoundCone = 6,

    /// <summary>A rounded rectangle revolved about local Y: Size.X its centre's distance from the
    /// axis, Size.Y its half width, Size.Z its half height, Size.W its corner radius. A ring,
    /// washer, disc or drum.</summary>
    RevolvedRectangle = 7,
}

/// <summary>How a shape combines with the field accumulated from the shapes before it.</summary>
public enum SdfOperation : byte
{
    Union = 0,

    /// <summary>Carves the shape out of the accumulated field, which keeps its material.</summary>
    Subtraction = 1,

    Intersection = 2,
}

/// <summary>Metallic-roughness surface values with linear colors.</summary>
public readonly record struct SdfMaterial(Vector3 Albedo, float Roughness = 0.5f, float Metallic = 0f, Vector3 Emissive = default)
{
    public static SdfMaterial Default { get; } = new(new Vector3(0.8f));
}

/// <summary>One primitive of the scene's distance field.</summary>
/// <remarks>Shapes fold in list order: each combines with everything before it, so a subtraction
/// carves all earlier shapes and none of the later ones.</remarks>
public record struct SdfShape
{
    public SdfShape()
    {
    }

    public SdfShapeKind Kind { get; set; }

    /// <summary>Local-to-world transform; rotation, translation and uniform scale only.</summary>
    /// <remarks>A distance survives only a similarity transform. Shear or non-uniform scale would
    /// make the marcher overstep, so <see cref="SdfField.Set(ReadOnlySpan{SdfShape})"/> rejects them.</remarks>
    public Matrix4x4 Transform { get; set; } = Matrix4x4.Identity;

    /// <summary>Local dimensions, interpreted by <see cref="Kind"/>.</summary>
    public Vector4 Size { get; set; } = Vector4.One;

    public SdfOperation Operation { get; set; }

    /// <summary>World-space blend radius of the operation; zero combines with a hard edge.</summary>
    public float Smoothness { get; set; }

    public SdfMaterial Material { get; set; } = SdfMaterial.Default;

    public static SdfShape Sphere(Vector3 center, float radius) => new()
    {
        Kind = SdfShapeKind.Sphere,
        Transform = Matrix4x4.CreateTranslation(center),
        Size = new Vector4(radius, 0f, 0f, 0f),
    };

    public static SdfShape Box(in Matrix4x4 transform, Vector3 halfExtents, float cornerRadius = 0f) => new()
    {
        Kind = SdfShapeKind.Box,
        Transform = transform,
        Size = new Vector4(halfExtents, cornerRadius),
    };

    public static SdfShape Capsule(in Matrix4x4 transform, float radius, float halfLength) => new()
    {
        Kind = SdfShapeKind.Capsule,
        Transform = transform,
        Size = new Vector4(radius, halfLength, 0f, 0f),
    };

    public static SdfShape Cylinder(in Matrix4x4 transform, float radius, float halfHeight, float edgeRadius = 0f) => new()
    {
        Kind = SdfShapeKind.Cylinder,
        Transform = transform,
        Size = new Vector4(radius, halfHeight, 0f, edgeRadius),
    };

    public static SdfShape Torus(in Matrix4x4 transform, float ringRadius, float tubeRadius) => new()
    {
        Kind = SdfShapeKind.Torus,
        Transform = transform,
        Size = new Vector4(ringRadius, tubeRadius, 0f, 0f),
    };

    /// <summary>A sphere of <paramref name="bottomRadius"/> at local −<paramref name="halfHeight"/>
    /// and one of <paramref name="topRadius"/> at +halfHeight, joined along their tangents.</summary>
    public static SdfShape RoundCone(in Matrix4x4 transform, float bottomRadius, float topRadius, float halfHeight) => new()
    {
        Kind = SdfShapeKind.RoundCone,
        Transform = transform,
        Size = new Vector4(bottomRadius, topRadius, halfHeight, 0f),
    };

    /// <summary>A rounded rectangle of <paramref name="halfWidth"/> by <paramref name="halfHeight"/>
    /// revolved about local Y at <paramref name="offset"/> from it: offset above halfWidth makes a
    /// ring or washer, offset zero a disc or drum.</summary>
    public static SdfShape RevolvedRectangle(in Matrix4x4 transform, float offset, float halfWidth, float halfHeight, float cornerRadius = 0f) => new()
    {
        Kind = SdfShapeKind.RevolvedRectangle,
        Transform = transform,
        Size = new Vector4(offset, halfWidth, halfHeight, cornerRadius),
    };

    /// <summary>A horizontal ground: everything below <paramref name="height"/> is solid.</summary>
    public static SdfShape Plane(float height = 0f) => new()
    {
        Kind = SdfShapeKind.Plane,
        Transform = Matrix4x4.CreateTranslation(0f, height, 0f),
        Size = Vector4.Zero,
    };
}

public enum SdfLightType : byte
{
    Directional = 0,
    Point = 1,
    Spot = 2,
}

/// <summary>One punctual light with a linear color.</summary>
/// <remarks>The renderer reads <see cref="SdfScene.Lights"/> every frame and retains no light, so a
/// host may update the lights it owns in place.</remarks>
public sealed record SdfLight
{
    public SdfLightType Type { get; set; }

    public Vector3 Position { get; set; }

    /// <summary>The direction from a lit surface toward the light: where a directional light
    /// shines from, and the reverse of the way a spot light points.</summary>
    public Vector3 Direction { get; set; } = Vector3.UnitY;

    public Vector3 Color { get; set; } = Vector3.One;

    public float Intensity { get; set; } = 1f;

    /// <summary>Distance at which a point or spot light's inverse-square falloff is windowed to
    /// zero; zero leaves it unbounded.</summary>
    public float Range { get; set; }

    /// <summary>Half-angle in radians within which a spot light is at full strength.</summary>
    public float InnerConeAngle { get; set; } = MathF.PI / 8f;

    /// <summary>Half-angle in radians at which a spot light reaches zero, below a right angle.</summary>
    public float OuterConeAngle { get; set; } = MathF.PI / 6f;

    /// <summary>Whether the light is occluded by marching the field toward it.</summary>
    public bool CastsShadows { get; set; } = true;
}

/// <summary>View and projection in the engine's row-vector convention, depth in [0, 1].</summary>
public struct SdfCamera
{
    public Matrix4x4 View;
    public Matrix4x4 Projection;
}

/// <summary>A three-color gradient used as background, ambient light and reflection.</summary>
public sealed record SdfSky
{
    public Vector3 Zenith { get; init; } = new(0.22f, 0.42f, 0.85f);
    public Vector3 Horizon { get; init; } = new(0.70f, 0.80f, 0.92f);
    public Vector3 Ground { get; init; } = new(0.24f, 0.22f, 0.20f);

    /// <summary>Scales the sky's contribution to surfaces without changing the background.</summary>
    public float AmbientIntensity { get; init; } = 1f;
}

/// <summary>The resolution soft shadows and ambient occlusion are marched at (<see cref="SdfTracing.ShadowResolution"/>).</summary>
public enum SdfShadowResolution
{
    /// <summary>Every pixel marches its own.</summary>
    Full,

    /// <summary>Once for every 2x2 pixels.</summary>
    Half,

    /// <summary>Once for every 4x4 pixels.</summary>
    Quarter,
}

/// <summary>Sphere-tracing budgets and the distance-field lighting terms.</summary>
public sealed record SdfTracing
{
    /// <summary>Field evaluations per primary ray, clamped to [1, 512].</summary>
    public int MaxSteps { get; init; } = 128;

    /// <summary>World distance past which a ray is sky, also bounded by the far plane.</summary>
    public float MaxDistance { get; init; } = 200f;

    /// <summary>Hit threshold at unit distance; it grows with distance like a pixel's footprint.</summary>
    public float SurfaceEpsilon { get; init; } = 0.001f;

    public bool Shadows { get; init; } = true;

    /// <summary>Penumbra sharpness: larger values give harder shadow edges.</summary>
    public float ShadowSharpness { get; init; } = 16f;

    /// <summary>The resolution the eye rays' soft shadows and ambient occlusion are marched at, where
    /// the shadow mask runs (<see cref="SdfFeatures.ShadowMask"/>).</summary>
    /// <remarks>Below <see cref="SdfShadowResolution.Full"/> they are marched once for each square of
    /// pixels and blended up for every pixel whose surface agrees with the texels around it; at
    /// silhouettes and creases a pixel marches its own. Lower is faster and softer.</remarks>
    public SdfShadowResolution ShadowResolution { get; init; } = SdfShadowResolution.Half;

    /// <summary>Strength of distance-field ambient occlusion in [0, 1].</summary>
    public float AmbientOcclusion { get; init; } = 1f;

    /// <summary>How far from a surface ambient occlusion samples the field, in world units; it
    /// notices occluders up to about twice as far.</summary>
    /// <remarks>The default suits metre-scale scenes. Every eye ray selects the shapes within
    /// twice this of it, so a longer reach makes every field sample along the ray dearer.</remarks>
    public float AmbientOcclusionReach { get; init; } = 0.13f;
}

/// <summary>Mirror reflections of the scene, traced through the field.</summary>
/// <remarks>Off, and on surfaces rougher than <see cref="MaxRoughness"/>, the mirror direction
/// shows the sky, or under irradiance probes their light from that side.</remarks>
public sealed record SdfReflections
{
    public bool Enabled { get; init; }

    /// <summary>The roughest surface that traces its reflection, in [0, 1]. One more ray is
    /// marched and shaded for each pixel of such a surface.</summary>
    public float MaxRoughness { get; init; } = 0.5f;

    /// <summary>Field evaluations per reflection ray, clamped to [1, 256].</summary>
    public int MaxSteps { get; init; } = 64;

    /// <summary>World distance past which a reflection ray shows the sky.</summary>
    public float MaxDistance { get; init; } = 60f;

    /// <summary>Whether reflected surfaces are shadowed, at one shadow ray per light.</summary>
    public bool Shadows { get; init; } = true;
}

/// <summary>Exponential fog between the eye and what it sees, optionally thinning with height.</summary>
public sealed record SdfFog
{
    public bool Enabled { get; init; }

    public Vector3 Color { get; init; } = new(0.62f, 0.70f, 0.80f);

    /// <summary>Extinction per world unit at <see cref="BaseHeight"/>.</summary>
    public float Density { get; init; } = 0.02f;

    /// <summary>How fast density falls with height, per world unit: density is multiplied by
    /// <c>exp(-HeightFalloff * (y - BaseHeight))</c>. Zero is uniform fog.</summary>
    public float HeightFalloff { get; init; }

    public float BaseHeight { get; init; }

    /// <summary>Distance from the eye at which fog begins.</summary>
    public float StartDistance { get; init; }

    /// <summary>The most fog may hide, in [0, 1]; the sky sits at the far distance behind it.</summary>
    public float MaxOpacity { get; init; } = 1f;
}

/// <summary>Global illumination from a grid of irradiance probes traced through the field.</summary>
/// <remarks>Each frame every probe traces <see cref="RaysPerProbe"/> rays and blends what they
/// return into its history. Inside the volume the probes replace the sky's ambient light: they
/// hold the sky as the scene occludes it and the light that lit surfaces bounce, one more bounce
/// per frame. Outside it the sky's ambient light is used unchanged.</remarks>
public sealed record SdfGi
{
    public bool Enabled { get; init; }

    /// <summary>World-space corners of the box the probes cover.</summary>
    public Vector3 BoundsMin { get; init; } = new(-8f, -0.5f, -8f);

    /// <inheritdoc cref="BoundsMin"/>
    public Vector3 BoundsMax { get; init; } = new(8f, 5.5f, 8f);

    /// <summary>Distance between probes. It grows as needed to keep the grid within
    /// <see cref="MaxProbes"/>; light varies no faster than this across a surface.</summary>
    public float ProbeSpacing { get; init; } = 1f;

    /// <summary>Upper bound on the probe count, clamped to [8, <see cref="SdfGiMath.MaxProbes"/>].</summary>
    public int MaxProbes { get; init; } = 2048;

    /// <summary>Rays each probe traces per frame, clamped to [4, <see cref="SdfGiMath.MaxRaysPerProbe"/>].</summary>
    public int RaysPerProbe { get; init; } = 32;

    /// <summary>How much of a probe's history survives a frame, in [0, 0.99]. Higher is smoother
    /// and slower to follow a change in the scene.</summary>
    /// <remarks>The rate is per frame, not per second: a change fades to a tenth of itself in
    /// ln 0.1 / ln Hysteresis frames, 28 at the default, which is half a second at 60 frames a
    /// second and a second at 30.</remarks>
    public float Hysteresis { get; init; } = 0.92f;

    /// <summary>Scales the probes' light on surfaces.</summary>
    public float Intensity { get; init; } = 1f;

    /// <summary>How much of the light a surface receives from the probes it returns to them, in
    /// [0, 1]. Zero keeps a single bounce.</summary>
    public float Bounce { get; init; } = 1f;

    /// <summary>World distance a probe ray travels before it reads the sky.</summary>
    public float MaxRayDistance { get; init; } = 40f;

    /// <summary>Weigh each probe by whether it sees the surface, from how far its rays went toward
    /// it (Majercik et al. 2019), which stops most light leaking through walls thinner than the
    /// spacing.</summary>
    /// <remarks>Each probe keeps the mean distance its rays travel and the mean of its square per
    /// direction, in an atlas of <see cref="SdfGiMath.DistanceTexels"/> squared texels a probe, and
    /// a lookup weighs a probe by the Chebyshev bound on its seeing a point that far: four texel
    /// reads a probe. The test is statistical: a wall thinner than the lookup's normal bias, a fifth
    /// of the spacing, seen from a probe at a grazing angle, can still pass some light, as can a
    /// wall a probe's rays have not yet found after it moved. Switching it on starts the probes over.</remarks>
    public bool Visibility { get; init; } = true;
}

/// <summary>Glow around pixels brighter than a threshold.</summary>
public sealed record SdfBloom
{
    public bool Enabled { get; init; }

    /// <summary>Linear brightness above which a pixel blooms.</summary>
    public float Threshold { get; init; } = 1f;

    /// <summary>Width of the soft onset below the threshold.</summary>
    public float Knee { get; init; } = 0.5f;

    public float Intensity { get; init; } = 0.08f;
}

/// <summary>Temporal anti-aliasing of the linear HDR frame, before bloom and tonemapping.</summary>
/// <remarks>Each frame's eye rays are jittered within their pixels and blended with the frames
/// before, reprojected through the camera and clamped to the current frame's neighbourhood, so
/// edges and shapes thinner than a pixel settle into their coverage, which FXAA on the tonemapped
/// frame cannot recover. Reprojection follows the camera only: a shape that moves between frames
/// is kept from ghosting by the clamp, and smoothed less while it moves. A host that cuts to
/// another view calls <see cref="SdfTemporalFeature.ResetHistory"/>.</remarks>
public sealed record SdfTemporal
{
    public bool Enabled { get; init; }

    /// <summary>How much of the history each frame keeps, from 0 to 0.98; halved toward fast motion.</summary>
    public float HistoryWeight { get; init; } = 0.9f;

    /// <summary>How many standard deviations of the current neighbourhood the history may lie outside it.</summary>
    public float VarianceGamma { get; init; } = 1.25f;

    /// <summary>The jitter's reach in pixels, from 0 to 2; 0 keeps every ray at its pixel's centre.</summary>
    public float JitterScale { get; init; } = 1f;
}

/// <summary>Fast approximate anti-aliasing of the tonemapped frame.</summary>
public sealed record SdfFxaa
{
    public bool Enabled { get; init; }

    /// <summary>Local contrast, relative to the brightest neighbor, above which an edge is smoothed.</summary>
    public float EdgeThreshold { get; init; } = 0.125f;

    /// <summary>Absolute contrast below which nothing is smoothed.</summary>
    public float MinimumThreshold { get; init; } = 0.0312f;

    /// <summary>Strength of the subpixel filter in [0, 1].</summary>
    public float SubpixelQuality { get; init; } = 0.75f;
}

public enum SdfTonemapMode : byte
{
    Linear = 0,
    Aces = 1,
}

public sealed record SdfTonemap
{
    public SdfTonemapMode Mode { get; init; } = SdfTonemapMode.Aces;
    public float Exposure { get; init; } = 1f;
}

/// <summary>The mutable CPU state consumed by one frame.</summary>
public sealed class SdfScene
{
    public SdfCamera Camera;
    public SdfSky Sky = new();
    public SdfTracing Tracing = new();
    public SdfTonemap Tonemap = new();
    public SdfReflections Reflections = new();
    public SdfFog Fog = new();
    public SdfGi Gi = new();
    public SdfBloom Bloom = new();
    public SdfTemporal Temporal = new();
    public SdfFxaa Fxaa = new();

    /// <summary>The field's primitives in fold order, at most <see cref="SdfRenderer.MaxShapes"/>.</summary>
    public List<SdfShape> Shapes { get; } = [];

    /// <summary>At most <see cref="SdfRenderer.MaxLights"/> lights.</summary>
    public List<SdfLight> Lights { get; } = [];

    /// <summary>Shape groups defined once, each in a space of its own, for <see cref="Instances"/>
    /// to place.</summary>
    /// <remarks>A group no instance places draws nothing, but is still validated. See
    /// <see cref="SdfShapeGroup"/> for what a group may hold.</remarks>
    public List<SdfShapeGroup> Groups { get; } = [];

    /// <summary>Copies of <see cref="Groups"/> placed in the scene, at most
    /// <see cref="SdfRenderer.MaxInstances"/>.</summary>
    /// <remarks>
    /// <para>An instance's shapes fold among themselves in their group's order, in the instance's
    /// space. The result unions with a hard edge after all of <see cref="Shapes"/> and every other
    /// instance, so an instance never blends with, and is never carved by, anything outside its
    /// group: a scene shape's subtraction or smooth union leaves it as it is, and two instances
    /// that touch meet at a crease.</para>
    /// <para>An instance's scale scales everything in its group, the blend radii
    /// (<see cref="SdfShape.Smoothness"/>) included, which stay in the group's units. A copy of the
    /// same shapes in <see cref="Shapes"/> keeps its radii in world units unless the host scales them.</para>
    /// <para>A group's shapes are stored once whatever the number of instances, and no instance
    /// counts toward <see cref="SdfRenderer.MaxShapes"/>. A scene with instances always runs the
    /// renderer's grid programs, whatever its shape count, and its grid is rebuilt whenever an
    /// instance or group changes. <see cref="SdfField"/> evaluates instances as the renderer does.</para>
    /// </remarks>
    public List<SdfInstance> Instances { get; } = [];
}

/// <summary>Shapes in a space of their own, which <see cref="SdfInstance"/> places in a scene.</summary>
/// <remarks>
/// <para>The shapes fold in list order, as <see cref="SdfScene.Shapes"/> do, and blend and carve
/// only one another. A group holds at most <see cref="SdfRenderer.MaxGroupShapes"/> shapes, and
/// no planes, which have no bounds an instance could place; a scene with such a group is refused
/// with <see cref="ArgumentException"/>. An empty group draws nothing.</para>
/// <para>A grid cell lists a group's shapes only near their bounds, except an intersection, which
/// removes everything outside it: a group holding one has all its shapes listed in every cell its
/// instances reach, so keep intersections to small groups.</para>
/// </remarks>
public sealed class SdfShapeGroup
{
    /// <summary>The group's shapes in fold order, in the group's own space.</summary>
    public List<SdfShape> Shapes { get; } = [];

    /// <summary>A simpler group the renderer draws in this one's place where an instance of it
    /// covers few pixels; null draws this group at every size.</summary>
    /// <remarks>
    /// <para>Each frame, an instance of this group whose bounding sphere spans fewer than
    /// <see cref="SdfStandIn.Pixels"/> pixels across, at its distance from the eye, is drawn as an
    /// instance of <see cref="SdfStandIn.Group"/> with the same transform; a stand-in may name a
    /// stand-in of its own, which takes over below its own threshold. Shadows, occlusion, reflections
    /// and probes see the stand-in too. <see cref="SdfField"/>, which answers the host's queries,
    /// always folds the groups the instances name.</para>
    /// <para>The stand-in is the host's to make: a few shapes in the group's colors that cover
    /// about what it covers, so that the swap is lost in a pixel or two of its outline.</para>
    /// <para>A change of group packs the instance again, as a move would, and rebuilds the grid. So
    /// that a moving camera does not rebuild it every frame, the renderer keeps its choice until the
    /// eye has moved a tenth of the distance at which the nearest instance would change: an instance
    /// may change up to about a tenth past its threshold. A camera that only turns changes nothing.</para>
    /// <para>Grid cells are sized leaving out instances of any group that stands in for another, so
    /// stand-ins, which are larger, do not widen the cells the detailed shapes near the eye are
    /// listed in.</para>
    /// </remarks>
    public SdfStandIn? StandIn { get; set; }
}

/// <summary>Which group stands in for another's instances where they look small, and below what size.</summary>
/// <param name="Group">An index into <see cref="SdfScene.Groups"/>, other than the group's own.</param>
/// <param name="Pixels">The diameter, in pixels of the frame's height, below which an instance's
/// bounding sphere draws the stand-in: its radius, blend margins included, over its distance from
/// the eye, through the projection's vertical scale.</param>
public readonly record struct SdfStandIn(int Group, float Pixels = 16f);

/// <summary>A copy of a <see cref="SdfShapeGroup"/> placed in a scene.</summary>
/// <param name="Group">An index into <see cref="SdfScene.Groups"/>.</param>
/// <param name="Transform">From the group's space to the world: a rotation, translation and
/// uniform scale, like <see cref="SdfShape.Transform"/>; anything else is refused with
/// <see cref="ArgumentException"/>. The scale applies to the group's blend radii as well.</param>
public readonly record struct SdfInstance(int Group, Matrix4x4 Transform);
