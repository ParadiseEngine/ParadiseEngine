using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>The camera's and the shadow casters' level of detail for one instance.</summary>
internal readonly record struct LodLevels(int Camera, int Shadow)
{
    public bool Shared => Camera == Shadow;
}

/// <summary>Chooses each instance's levels of detail by projected size, with hysteresis kept per instance.</summary>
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

    public LodLevels Select(PbrInstance instance, PbrLod settings, in Matrix4x4 viewProjection, float projectionScaleY)
    {
        var mesh = instance.Mesh;
        var lods = mesh.Lods;
        LodLevels levels;
        if (settings.ForcedLevel >= 0)
        {
            var forced = Math.Min(settings.ForcedLevel, lods.Length);
            levels = new LodLevels(forced, forced);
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

    /// <summary>The projected diameter of the primitives' bounds as a fraction of the view height.</summary>
    /// <remarks>Infinite, which keeps level 0, when the bounds are absent or their center is not in
    /// front of the camera.</remarks>
    /// <param name="projectionScaleY">The projection's Y scale (<c>M22</c>), unchanged by reversed depth and jitter.</param>
    public static float ScreenSize(ReadOnlySpan<PbrPrimitive> primitives, in Matrix4x4 model,
        in Matrix4x4 viewProjection, float projectionScaleY)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var primitive in primitives)
        {
            if (primitive.LocalMin == default && primitive.LocalMax == default) return float.PositiveInfinity;
            min = Vector3.Min(min, primitive.LocalMin);
            max = Vector3.Max(max, primitive.LocalMax);
        }
        if (!(min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z)) return float.PositiveInfinity;
        var center = Vector3.Transform((min + max) * 0.5f, model);
        var scale = MathF.Sqrt(MathF.Max(
            new Vector3(model.M11, model.M12, model.M13).LengthSquared(),
            MathF.Max(new Vector3(model.M21, model.M22, model.M23).LengthSquared(),
                new Vector3(model.M31, model.M32, model.M33).LengthSquared())));
        var radius = (max - min).Length() * 0.5f * scale;
        var w = Vector4.Transform(new Vector4(center, 1f), viewProjection).W;
        if (!(w > 1e-6f)) return float.PositiveInfinity;
        return radius * MathF.Abs(projectionScaleY) / w;
    }
}
