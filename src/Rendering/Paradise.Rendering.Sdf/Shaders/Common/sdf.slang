// Binding-free signed distance primitives and smooth CSG. SdfMath.cs mirrors every formula term
// for term as the CPU oracle; change both together.
#ifndef PARADISE_SDF_SLANG
#define PARADISE_SDF_SLANG

// The accumulated distance before any shape. sdfCombine tests for it and never computes with it:
// compilers may rearrange float expressions, and one that turns a blend into a + (b - a) * h, as
// Metal's does, loses a shape's distance beside a value this large.
static const float SDF_FAR = 1e9;

float sdfSphere(float3 p, float radius)
{
    return length(p) - radius;
}

float sdfBox(float3 p, float3 halfExtents, float cornerRadius)
{
    float3 q = abs(p) - (halfExtents - cornerRadius);
    return length(max(q, 0.0)) + min(max(q.x, max(q.y, q.z)), 0.0) - cornerRadius;
}

float sdfCapsule(float3 p, float radius, float halfLength)
{
    p.y -= clamp(p.y, -halfLength, halfLength);
    return length(p) - radius;
}

float sdfCylinder(float3 p, float radius, float halfHeight, float edgeRadius)
{
    float radial = length(p.xz) - (radius - edgeRadius);
    float axial = abs(p.y) - (halfHeight - edgeRadius);
    float outside = length(float2(max(radial, 0.0), max(axial, 0.0)));
    return min(max(radial, axial), 0.0) + outside - edgeRadius;
}

float sdfTorus(float3 p, float ringRadius, float tubeRadius)
{
    return length(float2(length(p.xz) - ringRadius, p.y)) - tubeRadius;
}

float sdfPlane(float3 p)
{
    return p.y;
}

// Two spheres along local Y, radius bottom at y = -halfHeight and top at +halfHeight, joined along
// their common tangents (Quilez's round cone). Exact. The radii differ by less than the spheres are
// apart, which SdfField.Set enforces.
float sdfRoundCone(float3 p, float bottom, float top, float halfHeight)
{
    float height = 2.0 * halfHeight;
    float b = (bottom - top) / height;
    float a = sqrt(1.0 - b * b);
    float2 q = float2(length(p.xz), p.y + halfHeight);
    float k = dot(q, float2(-b, a));
    if (k < 0.0) return length(q) - bottom;
    if (k > a * height) return length(q - float2(0.0, height)) - top;
    return dot(q, float2(a, b)) - bottom;
}

// A rounded rectangle, halfWidth across and halfHeight up with corners rounded by corner, revolved
// about local Y at offset from it: a ring, washer, disc or drum. Exact outside; inside, where the
// profile reaches past the axis (offset < halfWidth), the distance to a wall beyond the axis makes
// it a lower bound.
float sdfRevolvedRectangle(float3 p, float offset, float halfWidth, float halfHeight, float corner)
{
    float2 q = abs(float2(length(p.xz) - offset, p.y)) - (float2(halfWidth, halfHeight) - corner);
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - corner;
}

// kind follows SdfShapeKind: 0 sphere, 1 box, 2 capsule, 3 cylinder, 4 torus, 5 plane, 6 round
// cone, 7 revolved rectangle. The plane, in almost every scene and folded into every sample, is
// two tests in: placed after the kinds added later, it cost every scene 1-2% (#475).
float sdfPrimitive(float kind, float3 p, float4 size)
{
    if (kind < 2.5)
    {
        if (kind < 0.5) return sdfSphere(p, size.x);
        if (kind < 1.5) return sdfBox(p, size.xyz, size.w);
        return sdfCapsule(p, size.x, size.y);
    }
    if (kind < 4.5) return kind < 3.5 ? sdfCylinder(p, size.x, size.y, size.w) : sdfTorus(p, size.x, size.y);
    if (kind < 5.5) return sdfPlane(p);
    if (kind < 6.5) return sdfRoundCone(p, size.x, size.y, size.z);
    return sdfRevolvedRectangle(p, size.x, size.y, size.z, size.w);
}

// A direction from a vector, or straight up where the vector vanishes.
float3 sdfDirection(float3 v)
{
    float len = length(v);
    return len > 0.0 ? v / len : float3(0.0, 1.0, 0.0);
}

// The unit gradient of a primitive's local distance at p: the direction away from its nearest
// surface point. Inside a box or cylinder, the face nearest to p. SdfMath.PrimitiveGradient.
float3 sdfPrimitiveGradient(float kind, float3 p, float4 size)
{
    if (kind < 0.5) return sdfDirection(p);
    if (kind < 1.5)
    {
        float3 q = abs(p) - (size.xyz - size.w);
        float3 side = float3(p.x < 0.0 ? -1.0 : 1.0, p.y < 0.0 ? -1.0 : 1.0, p.z < 0.0 ? -1.0 : 1.0);
        if (max(q.x, max(q.y, q.z)) > 0.0) return sdfDirection(side * max(q, 0.0));
        if (q.x >= q.y && q.x >= q.z) return float3(side.x, 0.0, 0.0);
        return q.y >= q.z ? float3(0.0, side.y, 0.0) : float3(0.0, 0.0, side.z);
    }
    if (kind < 2.5) return sdfDirection(float3(p.x, p.y - clamp(p.y, -size.y, size.y), p.z));
    float ring = length(p.xz);
    float2 outward = ring > 0.0 ? p.xz / ring : float2(1.0, 0.0);
    if (kind < 3.5)
    {
        float radial = ring - (size.x - size.w);
        float axial = abs(p.y) - (size.y - size.w);
        float up = p.y < 0.0 ? -1.0 : 1.0;
        if (radial > 0.0 || axial > 0.0)
        {
            float2 w = float2(max(radial, 0.0), max(axial, 0.0));
            return sdfDirection(float3(outward.x * w.x, up * w.y, outward.y * w.x));
        }
        return radial > axial ? float3(outward.x, 0.0, outward.y) : float3(0.0, up, 0.0);
    }
    if (kind < 4.5)
    {
        float across = ring - size.x;
        return sdfDirection(float3(outward.x * across, p.y, outward.y * across));
    }
    if (kind < 5.5) return float3(0.0, 1.0, 0.0);
    if (kind < 6.5)
    {
        float height = 2.0 * size.z;
        float b = (size.x - size.y) / height;
        float a = sqrt(1.0 - b * b);
        float2 q = float2(ring, p.y + size.z);
        float k = dot(q, float2(-b, a));
        float2 away = k < 0.0 ? q : (k > a * height ? q - float2(0.0, height) : float2(a, b));
        return sdfDirection(float3(outward.x * away.x, away.y, outward.y * away.x));
    }
    float2 profile = float2(ring - size.x, p.y);
    float2 side = float2(profile.x < 0.0 ? -1.0 : 1.0, profile.y < 0.0 ? -1.0 : 1.0);
    float2 q = abs(profile) - (size.yz - size.w);
    float2 away;
    if (max(q.x, q.y) > 0.0) away = side * max(q, 0.0);
    else away = q.x >= q.y ? float2(side.x, 0.0) : float2(0.0, side.y);
    return sdfDirection(float3(outward.x * away.x, away.y, outward.y * away.x));
}

float sdfMix(float a, float b, float h)
{
    return a * (1.0 - h) + b * h;
}

// Folds one shape into the accumulated field. operation follows SdfOperation: 0 union,
// 1 subtraction, 2 intersection. shapeWeight is the shape's share of the blended material.
// Outside the blend radius the polynomial forms equal the hard operation exactly.
float sdfCombine(float operation, float accumulated, float shape, float smoothness, out float shapeWeight)
{
    // Nothing accumulated yet: a union starts the field, and there is nothing to carve or clip.
    if (accumulated >= SDF_FAR)
    {
        bool starts = operation < 0.5;
        shapeWeight = starts ? 1.0 : 0.0;
        return starts ? shape : accumulated;
    }
    bool hard = smoothness <= 0.0;
    if (operation > 0.5 && operation < 1.5)
    {
        shapeWeight = 0.0;
        if (hard) return max(accumulated, -shape);
        float h = saturate(0.5 - 0.5 * (accumulated + shape) / smoothness);
        return sdfMix(accumulated, -shape, h) + smoothness * h * (1.0 - h);
    }
    if (operation >= 1.5)
    {
        if (hard)
        {
            shapeWeight = shape > accumulated ? 1.0 : 0.0;
            return max(accumulated, shape);
        }
        float h = saturate(0.5 + 0.5 * (shape - accumulated) / smoothness);
        shapeWeight = h;
        return sdfMix(accumulated, shape, h) + smoothness * h * (1.0 - h);
    }
    if (hard)
    {
        shapeWeight = shape < accumulated ? 1.0 : 0.0;
        return min(accumulated, shape);
    }
    float h = saturate(0.5 + 0.5 * (accumulated - shape) / smoothness);
    shapeWeight = h;
    return sdfMix(accumulated, shape, h) - smoothness * h * (1.0 - h);
}

// How far sdfCombine moves the field toward a shape, in [0, 1]: the factor that mixes the two
// gradients, which the blend's correction term leaves alone. For a union or an intersection it is
// the shape's material weight; a subtraction mixes toward the carved shape, -shape, though it
// leaves the material alone.
float sdfGradientWeight(float operation, float accumulated, float shape, float smoothness, float shapeWeight)
{
    if (operation < 0.5 || operation >= 1.5 || accumulated >= SDF_FAR) return shapeWeight;
    if (smoothness <= 0.0) return -shape > accumulated ? 1.0 : 0.0;
    return saturate(0.5 - 0.5 * (accumulated + shape) / smoothness);
}

#endif // PARADISE_SDF_SLANG
