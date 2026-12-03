using System.Numerics;

namespace Paradise.Rendering.Sdf;

/// <summary>CPU twins of the distance functions in <c>Common/sdf.slang</c>.</summary>
/// <remarks>The formulas match the shader term for term so <see cref="SdfField"/> is an oracle
/// for what the GPU traces. Change both together.</remarks>
public static class SdfMath
{
    /// <summary>The accumulated distance before any shape.</summary>
    /// <remarks><see cref="Combine"/> tests for it and never computes with it: a shader compiler
    /// that rearranges a blend into <c>a + (b − a)·h</c>, as Metal's does, loses a shape's distance
    /// beside a value this large.</remarks>
    public const float Far = 1e9f;

    public static float Sphere(Vector3 point, float radius) => point.Length() - radius;

    public static float Box(Vector3 point, Vector3 halfExtents, float cornerRadius)
    {
        var q = Vector3.Abs(point) - (halfExtents - new Vector3(cornerRadius));
        return Vector3.Max(q, Vector3.Zero).Length() + MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0f) - cornerRadius;
    }

    public static float Capsule(Vector3 point, float radius, float halfLength)
    {
        point.Y -= Math.Clamp(point.Y, -halfLength, halfLength);
        return point.Length() - radius;
    }

    public static float Cylinder(Vector3 point, float radius, float halfHeight, float edgeRadius)
    {
        var radial = MathF.Sqrt(point.X * point.X + point.Z * point.Z) - (radius - edgeRadius);
        var axial = MathF.Abs(point.Y) - (halfHeight - edgeRadius);
        var outside = new Vector2(MathF.Max(radial, 0f), MathF.Max(axial, 0f)).Length();
        return MathF.Min(MathF.Max(radial, axial), 0f) + outside - edgeRadius;
    }

    public static float Torus(Vector3 point, float ringRadius, float tubeRadius)
    {
        var ring = MathF.Sqrt(point.X * point.X + point.Z * point.Z) - ringRadius;
        return new Vector2(ring, point.Y).Length() - tubeRadius;
    }

    public static float Plane(Vector3 point) => point.Y;

    /// <summary>Two spheres along local Y, <paramref name="bottom"/> at −halfHeight and
    /// <paramref name="top"/> at +halfHeight, joined along their common tangents. Exact.</summary>
    public static float RoundCone(Vector3 point, float bottom, float top, float halfHeight)
    {
        var height = 2f * halfHeight;
        var b = (bottom - top) / height;
        var a = MathF.Sqrt(1f - b * b);
        var q = new Vector2(MathF.Sqrt(point.X * point.X + point.Z * point.Z), point.Y + halfHeight);
        var k = Vector2.Dot(q, new Vector2(-b, a));
        if (k < 0f) return q.Length() - bottom;
        if (k > a * height) return (q - new Vector2(0f, height)).Length() - top;
        return Vector2.Dot(q, new Vector2(a, b)) - bottom;
    }

    /// <summary>A rounded rectangle revolved about local Y at <paramref name="offset"/> from it.
    /// Exact outside; inside a lower bound where the profile reaches past the axis.</summary>
    public static float RevolvedRectangle(Vector3 point, float offset, float halfWidth, float halfHeight, float corner)
    {
        var q = Vector2.Abs(new Vector2(MathF.Sqrt(point.X * point.X + point.Z * point.Z) - offset, point.Y))
            - (new Vector2(halfWidth, halfHeight) - new Vector2(corner));
        return Vector2.Max(q, Vector2.Zero).Length() + MathF.Min(MathF.Max(q.X, q.Y), 0f) - corner;
    }

    /// <summary>The local-space distance of one primitive, before its uniform scale.</summary>
    public static float Primitive(SdfShapeKind kind, Vector3 point, Vector4 size) => kind switch
    {
        SdfShapeKind.Sphere => Sphere(point, size.X),
        SdfShapeKind.Box => Box(point, new Vector3(size.X, size.Y, size.Z), size.W),
        SdfShapeKind.Capsule => Capsule(point, size.X, size.Y),
        SdfShapeKind.Cylinder => Cylinder(point, size.X, size.Y, size.W),
        SdfShapeKind.Torus => Torus(point, size.X, size.Y),
        SdfShapeKind.RoundCone => RoundCone(point, size.X, size.Y, size.Z),
        SdfShapeKind.RevolvedRectangle => RevolvedRectangle(point, size.X, size.Y, size.Z, size.W),
        _ => Plane(point),
    };

    /// <summary>The unit gradient of a primitive's local distance: the direction away from its
    /// nearest surface point, and inside a box or cylinder the nearest face's.</summary>
    public static Vector3 PrimitiveGradient(SdfShapeKind kind, Vector3 point, Vector4 size)
    {
        switch (kind)
        {
            case SdfShapeKind.Sphere:
                return Direction(point);
            case SdfShapeKind.Box:
            {
                var q = Vector3.Abs(point) - (new Vector3(size.X, size.Y, size.Z) - new Vector3(size.W));
                var side = new Vector3(point.X < 0f ? -1f : 1f, point.Y < 0f ? -1f : 1f, point.Z < 0f ? -1f : 1f);
                if (MathF.Max(q.X, MathF.Max(q.Y, q.Z)) > 0f) return Direction(side * Vector3.Max(q, Vector3.Zero));
                if (q.X >= q.Y && q.X >= q.Z) return new Vector3(side.X, 0f, 0f);
                return q.Y >= q.Z ? new Vector3(0f, side.Y, 0f) : new Vector3(0f, 0f, side.Z);
            }
            case SdfShapeKind.Capsule:
                return Direction(new Vector3(point.X, point.Y - Math.Clamp(point.Y, -size.Y, size.Y), point.Z));
            case SdfShapeKind.Cylinder:
            case SdfShapeKind.Torus:
            {
                var ring = MathF.Sqrt(point.X * point.X + point.Z * point.Z);
                var outward = ring > 0f ? new Vector2(point.X, point.Z) / ring : Vector2.UnitX;
                if (kind == SdfShapeKind.Torus)
                {
                    var across = ring - size.X;
                    return Direction(new Vector3(outward.X * across, point.Y, outward.Y * across));
                }
                var radial = ring - (size.X - size.W);
                var axial = MathF.Abs(point.Y) - (size.Y - size.W);
                var up = point.Y < 0f ? -1f : 1f;
                if (radial > 0f || axial > 0f)
                {
                    var w = new Vector2(MathF.Max(radial, 0f), MathF.Max(axial, 0f));
                    return Direction(new Vector3(outward.X * w.X, up * w.Y, outward.Y * w.X));
                }
                return radial > axial ? new Vector3(outward.X, 0f, outward.Y) : new Vector3(0f, up, 0f);
            }
            case SdfShapeKind.RoundCone:
            case SdfShapeKind.RevolvedRectangle:
            {
                var ring = MathF.Sqrt(point.X * point.X + point.Z * point.Z);
                var outward = ring > 0f ? new Vector2(point.X, point.Z) / ring : Vector2.UnitX;
                Vector2 away;
                if (kind == SdfShapeKind.RoundCone)
                {
                    var height = 2f * size.Z;
                    var b = (size.X - size.Y) / height;
                    var a = MathF.Sqrt(1f - b * b);
                    var q = new Vector2(ring, point.Y + size.Z);
                    var k = Vector2.Dot(q, new Vector2(-b, a));
                    away = k < 0f ? q : (k > a * height ? q - new Vector2(0f, height) : new Vector2(a, b));
                }
                else
                {
                    var profile = new Vector2(ring - size.X, point.Y);
                    var side = new Vector2(profile.X < 0f ? -1f : 1f, profile.Y < 0f ? -1f : 1f);
                    var q = Vector2.Abs(profile) - (new Vector2(size.Y, size.Z) - new Vector2(size.W));
                    if (MathF.Max(q.X, q.Y) > 0f) away = side * Vector2.Max(q, Vector2.Zero);
                    else away = q.X >= q.Y ? new Vector2(side.X, 0f) : new Vector2(0f, side.Y);
                }
                return Direction(new Vector3(outward.X * away.X, away.Y, outward.Y * away.X));
            }
            default:
                return Vector3.UnitY;
        }
    }

    /// <summary>How far <see cref="Combine"/> moves the field toward a shape, in [0, 1]: the factor
    /// that mixes the two gradients, which the blend's correction term leaves alone.</summary>
    /// <remarks>For a union or an intersection it is the shape's material weight; a subtraction
    /// mixes toward the carved shape, −shape, though it leaves the material alone.</remarks>
    public static float GradientWeight(SdfOperation operation, float accumulated, float shape, float smoothness, float shapeWeight)
    {
        if (operation != SdfOperation.Subtraction || accumulated >= Far) return shapeWeight;
        if (smoothness <= 0f) return -shape > accumulated ? 1f : 0f;
        return Saturate(0.5f - 0.5f * (accumulated + shape) / smoothness);
    }

    /// <summary>Folds one shape's distance into the accumulated field.</summary>
    /// <param name="shapeWeight">The share of the shape's material in the result.</param>
    /// <remarks>Polynomial smooth minimum and maximum: outside the blend radius they equal the
    /// hard operation exactly, which is what lets the union skip distant shapes.</remarks>
    public static float Combine(SdfOperation operation, float accumulated, float shape, float smoothness, out float shapeWeight)
    {
        // Nothing accumulated yet: a union starts the field, and there is nothing to carve or clip.
        if (accumulated >= Far)
        {
            var starts = operation == SdfOperation.Union;
            shapeWeight = starts ? 1f : 0f;
            return starts ? shape : accumulated;
        }
        var hard = smoothness <= 0f;
        float h;
        switch (operation)
        {
            case SdfOperation.Subtraction:
                shapeWeight = 0f;
                if (hard) return MathF.Max(accumulated, -shape);
                h = Saturate(0.5f - 0.5f * (accumulated + shape) / smoothness);
                return Mix(accumulated, -shape, h) + smoothness * h * (1f - h);
            case SdfOperation.Intersection:
                if (hard)
                {
                    shapeWeight = shape > accumulated ? 1f : 0f;
                    return MathF.Max(accumulated, shape);
                }
                h = Saturate(0.5f + 0.5f * (shape - accumulated) / smoothness);
                shapeWeight = h;
                return Mix(accumulated, shape, h) + smoothness * h * (1f - h);
            default:
                if (hard)
                {
                    shapeWeight = shape < accumulated ? 1f : 0f;
                    return MathF.Min(accumulated, shape);
                }
                h = Saturate(0.5f + 0.5f * (accumulated - shape) / smoothness);
                shapeWeight = h;
                return Mix(accumulated, shape, h) - smoothness * h * (1f - h);
        }
    }

    /// <summary>The ray the renderer traces through a screen point, from the near plane.</summary>
    /// <param name="screen">Pixels from the top-left corner; a pixel's center is at +0.5.</param>
    /// <param name="length">Distance from the near plane to the far plane along the ray.</param>
    public static bool TryScreenPointToRay(
        Vector2 screen, Vector2 viewportSize, in Matrix4x4 viewProjection,
        out Vector3 origin, out Vector3 direction, out float length)
    {
        origin = default;
        direction = default;
        length = 0f;
        if (viewportSize.X <= 0f || viewportSize.Y <= 0f) return false;
        if (!Matrix4x4.Invert(viewProjection, out var inverse)) return false;

        var ndc = new Vector2(screen.X / viewportSize.X * 2f - 1f, 1f - screen.Y / viewportSize.Y * 2f);
        var near = Vector4.Transform(new Vector4(ndc, 0f, 1f), inverse);
        var far = Vector4.Transform(new Vector4(ndc, 1f, 1f), inverse);
        if (MathF.Abs(near.W) < 1e-12f || MathF.Abs(far.W) < 1e-12f) return false;

        origin = new Vector3(near.X, near.Y, near.Z) / near.W;
        var span = new Vector3(far.X, far.Y, far.Z) / far.W - origin;
        length = span.Length();
        if (!(length > 1e-6f)) return false;
        direction = span / length;
        return true;
    }

    /// <summary>How much of the fog's color covers a point <paramref name="distance"/> along a
    /// view ray from <paramref name="eye"/>, in [0, 1]. Twin of the shader's <c>sdfApplyFog</c>,
    /// for a host that fogs its own geometry to match.</summary>
    public static float FogOpacity(SdfFog fog, Vector3 eye, Vector3 direction, float distance)
    {
        ArgumentNullException.ThrowIfNull(fog);
        if (!fog.Enabled || !(fog.Density > 0f)) return 0f;
        var start = MathF.Max(fog.StartDistance, 0f);
        var travelled = MathF.Max(distance - start, 0f);
        var depth = fog.Density * travelled;
        if (fog.HeightFalloff > 0f)
        {
            var height = eye.Y + direction.Y * start - fog.BaseHeight;
            // Along the ray the density is its value at the start times exp(-rate * s), whose
            // integral is the distance itself for a level ray.
            var rate = fog.HeightFalloff * direction.Y;
            var rise = rate * travelled;
            var thickness = MathF.Abs(rise) > 1e-4f ? (1f - MathF.Exp(-Math.Clamp(rise, -60f, 60f))) / rate : travelled;
            depth = fog.Density * MathF.Exp(Math.Clamp(-fog.HeightFalloff * height, -60f, 60f)) * thickness;
        }
        return MathF.Min(1f - MathF.Exp(-depth), Math.Clamp(fog.MaxOpacity, 0f, 1f));
    }

    internal static bool IsFinite(in Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
        && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
        && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
        && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

    private static float Mix(float a, float b, float h) => a * (1f - h) + b * h;

    private static Vector3 Direction(Vector3 value)
    {
        var length = value.Length();
        return length > 0f ? value / length : Vector3.UnitY;
    }

    private static float Saturate(float value) => Math.Clamp(value, 0f, 1f);
}
