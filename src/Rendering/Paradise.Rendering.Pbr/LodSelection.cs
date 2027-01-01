using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>The camera's and the shadow casters' level of detail for one instance.</summary>
internal readonly record struct LodLevels(int Camera, int Shadow)
{
    public bool Shared => Camera == Shadow;
}

/// <summary>Chooses each instance's levels of detail by projected size or error, with hysteresis kept per instance.</summary>
/// <remarks>The CPU reference for level selection. Levels are remembered by instance identity for the
/// next frame only, so removed instances are forgotten and a reused instance continues where it was.</remarks>
internal sealed class LodSelection
{
    private Dictionary<PbrInstance, LodLevels> _previous = new(ReferenceEqualityComparer.Instance);
    private Dictionary<PbrInstance, LodLevels> _current = new(ReferenceEqualityComparer.Instance);
    private PbrScene? _scene;

    /// <summary>Starts a frame of <paramref name="scene"/>; another scene starts without remembered levels.</summary>
    public void Begin(PbrScene scene)
    {
        (_previous, _current) = (_current, _previous);
        _current.Clear();
        if (ReferenceEquals(_scene, scene)) return;
        _previous.Clear();
        _scene = scene;
    }

    /// <summary>Whether <paramref name="mesh"/>'s levels are chosen by their geometric errors.</summary>
    public static bool ByError(PbrMesh mesh) => mesh.Lods.Length > 0 && mesh.Lods[0].GeometricError.HasValue;

    /// <param name="viewHeight">The finished frame's height in pixels, not the render size's, which only levels chosen by error depend on.</param>
    public LodLevels Select(PbrInstance instance, PbrLod settings, in Matrix4x4 viewProjection, float projectionScaleY, float viewHeight)
    {
        var mesh = instance.Mesh;
        var lods = mesh.Lods;
        LodLevels levels;
        if (settings.ForcedLevel >= 0)
        {
            var forced = Math.Min(settings.ForcedLevel, lods.Length);
            levels = new LodLevels(forced, forced);
        }
        else if (ByError(mesh))
        {
            levels = SelectByError(instance, settings,
                PixelsPerUnit(mesh.Primitives, instance.Model, viewProjection, projectionScaleY, viewHeight));
        }
        else
        {
            var size = ScreenSize(mesh.Primitives, instance.Model, viewProjection, projectionScaleY)
                * Finite(settings.Bias) * Finite(instance.LodBias);
            var hysteresis = Math.Clamp(Finite(settings.Hysteresis), 0f, 0.9f);
            if (!_previous.TryGetValue(instance, out var previous))
            {
                previous = new LodLevels(Level(size, lods, 0, 0f), Level(size * Finite(settings.ShadowBias), lods, 0, 0f));
                hysteresis = 0f;
            }
            levels = new LodLevels(
                Level(size, lods, previous.Camera, hysteresis),
                Level(size * Finite(settings.ShadowBias), lods, previous.Shadow, hysteresis));
        }
        _current[instance] = levels;
        return levels;
    }

    private LodLevels SelectByError(PbrInstance instance, PbrLod settings, float pixelsPerUnit)
    {
        if (float.IsPositiveInfinity(pixelsPerUnit)) return default;
        var lods = instance.Mesh.Lods;
        var maxPixels = Finite(settings.MaxErrorPixels);
        var camera = pixelsPerUnit * Finite(settings.Bias) * Finite(instance.LodBias);
        var shadow = camera * Finite(settings.ShadowBias);
        var hysteresis = Math.Clamp(Finite(settings.Hysteresis), 0f, 0.9f);
        if (!_previous.TryGetValue(instance, out var previous)) hysteresis = 0f;
        return new LodLevels(
            LevelByError(camera, lods, previous.Camera, hysteresis, maxPixels),
            LevelByError(shadow, lods, previous.Shadow, hysteresis, maxPixels));
    }

    /// <summary>A bias or band as selection applies it: non-negative, and one where it is not finite.</summary>
    internal static float Finite(float value) => float.IsFinite(value) ? MathF.Max(value, 0f) : 1f;

    /// <summary>The level for <paramref name="size"/>, leaving <paramref name="previous"/> only once
    /// the size is past a threshold by the <paramref name="hysteresis"/> fraction.</summary>
    public static int Level(float size, ReadOnlySpan<PbrMeshLod> lods, int previous, float hysteresis)
    {
        var level = Math.Clamp(previous, 0, lods.Length);
        while (level < lods.Length && size < lods[level].ScreenSize * (1f - hysteresis)) level++;
        while (level > 0 && size >= lods[level - 1].ScreenSize * (1f + hysteresis)) level--;
        return level;
    }

    /// <summary>The coarsest level whose error covers at most <paramref name="maxPixels"/>, leaving
    /// <paramref name="previous"/> only once an error is past them by the <paramref name="hysteresis"/> fraction.</summary>
    public static int LevelByError(float pixelsPerUnit, ReadOnlySpan<PbrMeshLod> lods, int previous, float hysteresis, float maxPixels)
    {
        var level = Math.Clamp(previous, 0, lods.Length);
        while (level < lods.Length && lods[level].GeometricError!.Value * pixelsPerUnit <= maxPixels * (1f - hysteresis)) level++;
        while (level > 0 && lods[level - 1].GeometricError!.Value * pixelsPerUnit > maxPixels * (1f + hysteresis)) level--;
        return level;
    }

    /// <summary>The most pixels a length of one, in the mesh's own units and across the view, covers anywhere in the
    /// primitives' bounding sphere.</summary>
    /// <remarks>Infinite, which keeps level 0, when the bounds are absent or their sphere reaches the camera's plane.</remarks>
    public static float PixelsPerUnit(ReadOnlySpan<PbrPrimitive> primitives, in Matrix4x4 model,
        in Matrix4x4 viewProjection, float projectionScaleY, float viewHeight)
    {
        if (!TrySphere(primitives, model, out var center, out var radius, out var scale)) return float.PositiveInfinity;
        var nearest = Vector4.Transform(new Vector4(center, 1f), viewProjection).W - radius * DepthPerUnit(viewProjection);
        if (!(nearest > 1e-6f)) return float.PositiveInfinity;
        return scale * PixelScale(projectionScaleY, viewHeight) / nearest;
    }

    /// <summary>The pixels a world length of one, across the view, covers at a clip w of one.</summary>
    public static float PixelScale(float projectionScaleY, float viewHeight) => MathF.Abs(projectionScaleY) * viewHeight * 0.5f;

    /// <summary>How much clip w changes over a world length of one along the view: 1 for a perspective view, 0 for an orthographic one.</summary>
    public static float DepthPerUnit(in Matrix4x4 viewProjection) =>
        new Vector3(viewProjection.M14, viewProjection.M24, viewProjection.M34).Length();

    /// <summary>The projected diameter of the primitives' bounds as a fraction of the view height.</summary>
    /// <remarks>Infinite, which keeps level 0, when the bounds are absent or their center is not in
    /// front of the camera.</remarks>
    /// <param name="projectionScaleY">The projection's Y scale (<c>M22</c>), unchanged by reversed depth and jitter.</param>
    public static float ScreenSize(ReadOnlySpan<PbrPrimitive> primitives, in Matrix4x4 model,
        in Matrix4x4 viewProjection, float projectionScaleY)
    {
        if (!TrySphere(primitives, model, out var center, out var radius, out _)) return float.PositiveInfinity;
        var w = Vector4.Transform(new Vector4(center, 1f), viewProjection).W;
        if (!(w > 1e-6f)) return float.PositiveInfinity;
        return radius * MathF.Abs(projectionScaleY) / w;
    }

    /// <summary>The world sphere around the primitives' bounds, and the model's largest axis scale; false where any bounds are absent.</summary>
    private static bool TrySphere(ReadOnlySpan<PbrPrimitive> primitives, in Matrix4x4 model, out Vector3 center, out float radius, out float scale)
    {
        center = default;
        radius = scale = 0f;
        if (!TryLocalSphere(primitives, out var sphere)) return false;
        WorldSphere(sphere, model, out center, out radius, out scale);
        return true;
    }

    public static void WorldSphere(Vector4 sphere, in Matrix4x4 model, out Vector3 center, out float radius, out float scale)
    {
        center = Vector3.Transform(new Vector3(sphere.X, sphere.Y, sphere.Z), model);
        scale = MathF.Sqrt(MathF.Max(
            new Vector3(model.M11, model.M12, model.M13).LengthSquared(),
            MathF.Max(new Vector3(model.M21, model.M22, model.M23).LengthSquared(),
                new Vector3(model.M31, model.M32, model.M33).LengthSquared())));
        radius = sphere.W * scale;
    }

    /// <summary>The center and half diagonal of the primitives' bounds; false where any are absent.</summary>
    public static bool TryLocalSphere(ReadOnlySpan<PbrPrimitive> primitives, out Vector4 sphere)
    {
        sphere = default;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var primitive in primitives)
        {
            if (primitive.LocalMin == default && primitive.LocalMax == default) return false;
            min = Vector3.Min(min, primitive.LocalMin);
            max = Vector3.Max(max, primitive.LocalMax);
        }
        if (!(min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z)) return false;
        sphere = new Vector4((min + max) * 0.5f, (max - min).Length() * 0.5f);
        return true;
    }
}
