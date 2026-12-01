using System.Numerics;

namespace Paradise.Physics;

/// <summary>Analytic per-primitive raycasts, computed in collider-local space.</summary>
internal static class RaycastQueries
{
    private const float Epsilon = 1e-12f;

    /// <summary>
    /// Casts the segment start → end against a collider at the given pose.
    /// A start point inside the collider hits at fraction 0 with the normal facing back along the ray.
    /// </summary>
    public static bool Raycast(in Collider collider, in RigidTransform transform,
        Vector3 start, Vector3 end, out float fraction, out Vector3 surfaceNormal)
    {
        Vector3 localStart = transform.InverseTransform(start);
        Vector3 localDisplacement = transform.InverseTransformDirection(end - start);

        bool hit;
        Vector3 localNormal;
        switch (collider.Type)
        {
            case ColliderType.Sphere:
                hit = RaySphere(localStart, localDisplacement, collider.Sphere.Radius, out fraction, out localNormal);
                break;
            case ColliderType.Capsule:
                hit = RayCapsule(localStart, localDisplacement, collider.Capsule.Radius, collider.Capsule.HalfLength, out fraction, out localNormal);
                break;
            case ColliderType.Box:
            default:
                hit = RayBox(localStart, localDisplacement, collider.Box.HalfExtents, out fraction, out localNormal);
                break;
        }

        if (!hit)
        {
            surfaceNormal = default;
            return false;
        }

        if (fraction < 0f)
        {
            // Started inside: report the entry point with a normal facing back along the ray.
            fraction = 0f;
            Vector3 displacement = end - start;
            float length = displacement.Length();
            surfaceNormal = length > Epsilon ? -displacement / length : Vector3.UnitY;
            return true;
        }

        surfaceNormal = transform.TransformDirection(localNormal);
        return true;
    }

    /// <summary>Negative fraction means the ray starts inside (caller converts per convention).</summary>
    /// <remarks>
    /// The textbook discriminant <c>b² − ac</c> subtracts two terms near <c>|d|²|o|²</c>, which cancel away the
    /// answer in single precision once the ray is long or starts far off. This measures the closest approach from
    /// the unit direction instead, takes the near root without cancellation, and rebuilds the hit point from the
    /// closest-approach point, so it lies on the surface and its normal has unit length.
    /// </remarks>
    private static bool RaySphere(Vector3 origin, Vector3 displacement, float radius, out float fraction, out Vector3 normal)
    {
        fraction = 0f;
        normal = default;
        float radiusSquared = radius * radius;
        float c = Vector3.Dot(origin, origin) - radiusSquared;
        if (c <= 0f)
        {
            fraction = -1f;
            return true;
        }

        if (!TryNearRoot(origin, displacement, radiusSquared, c, out float distance, out Vector3 surface))
        {
            return false;
        }

        fraction = distance / displacement.Length();
        normal = Vector3.Normalize(surface);
        return true;
    }

    /// <summary>The distance along a segment starting outside to the point where it enters the sphere of the given squared radius about the origin.</summary>
    /// <param name="outside"><c>|origin|² − radius²</c>, positive.</param>
    /// <param name="surface">The entry point.</param>
    private static bool TryNearRoot(Vector3 origin, Vector3 displacement, float radiusSquared, float outside,
        out float distance, out Vector3 surface)
    {
        distance = 0f;
        surface = default;
        float lengthSquared = Vector3.Dot(displacement, displacement);
        if (lengthSquared < Epsilon) return false;

        float length = MathF.Sqrt(lengthSquared);
        Vector3 direction = displacement / length;
        float along = Vector3.Dot(origin, direction);
        if (along >= 0f) return false; // moving away

        Vector3 closest = origin - direction * along;
        float halfChordSquared = radiusSquared - Vector3.Dot(closest, closest);
        if (halfChordSquared < 0f) return false;

        float halfChord = MathF.Sqrt(halfChordSquared);
        distance = outside / (halfChord - along);
        if (distance > length) return false;

        surface = closest - direction * halfChord;
        return true;
    }

    private static bool RayBox(Vector3 origin, Vector3 displacement, Vector3 halfExtents, out float fraction, out Vector3 normal)
    {
        fraction = 0f;
        normal = default;
        float tMin = float.NegativeInfinity;
        float tMax = float.PositiveInfinity;
        int enterAxis = -1;
        float enterSign = 0f;

        for (int axis = 0; axis < 3; axis++)
        {
            float s = Axis(origin, axis);
            float d = Axis(displacement, axis);
            float e = Axis(halfExtents, axis);
            if (MathF.Abs(d) < Epsilon)
            {
                if (s < -e || s > e)
                {
                    return false;
                }
                continue;
            }

            float inv = 1f / d;
            float t1 = (-e - s) * inv;
            float t2 = (e - s) * inv;
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tMin)
            {
                tMin = t1;
                enterAxis = axis;
                enterSign = d > 0f ? -1f : 1f;
            }
            if (t2 < tMax) tMax = t2;
            if (tMin > tMax)
            {
                return false;
            }
        }

        if (tMax < 0f || tMin > 1f)
        {
            return false;
        }

        if (tMin < 0f)
        {
            fraction = -1f; // started inside
            return true;
        }

        fraction = tMin;
        normal = enterAxis switch
        {
            0 => new Vector3(enterSign, 0f, 0f),
            1 => new Vector3(0f, enterSign, 0f),
            _ => new Vector3(0f, 0f, enterSign),
        };
        return true;
    }

    private static bool RayCapsule(Vector3 origin, Vector3 displacement, float radius, float halfLength, out float fraction, out Vector3 normal)
    {
        var segmentTop = new Vector3(0f, halfLength, 0f);
        var segmentBottom = new Vector3(0f, -halfLength, 0f);
        if (ClosestPoints.PointSegmentDistanceSquared(origin, segmentBottom, segmentTop) <= radius * radius)
        {
            fraction = -1f;
            normal = default;
            return true;
        }

        bool found = false;
        float best = float.PositiveInfinity;
        Vector3 bestNormal = default;

        // Cylinder wall: the same circle solve in the XZ plane, valid only within the segment's Y range.
        var planarOrigin = new Vector3(origin.X, 0f, origin.Z);
        var planarDisplacement = new Vector3(displacement.X, 0f, displacement.Z);
        float radiusSquared = radius * radius;
        float outside = Vector3.Dot(planarOrigin, planarOrigin) - radiusSquared;
        if (outside > 0f
            && TryNearRoot(planarOrigin, planarDisplacement, radiusSquared, outside, out float planarDistance, out Vector3 wall))
        {
            // The planar displacement scales with the full one, so its fraction is the segment's.
            float t = planarDistance / planarDisplacement.Length();
            float y = origin.Y + displacement.Y * t;
            if (MathF.Abs(y) <= halfLength)
            {
                found = true;
                best = t;
                bestNormal = Vector3.Normalize(wall);
            }
        }

        // Cap spheres.
        foreach (float capY in stackalloc[] { halfLength, -halfLength })
        {
            var cap = new Vector3(0f, capY, 0f);
            if (RaySphere(origin - cap, displacement, radius, out float t, out Vector3 n) && t >= 0f && t < best)
            {
                found = true;
                best = t;
                bestNormal = n;
            }
        }

        fraction = best;
        normal = bestNormal;
        return found;
    }

    private static float Axis(Vector3 v, int axis) => axis switch { 0 => v.X, 1 => v.Y, _ => v.Z };
}
