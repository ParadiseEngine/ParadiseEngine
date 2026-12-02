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

// kind follows SdfShapeKind: 0 sphere, 1 box, 2 capsule, 3 cylinder, 4 torus, 5 plane.
float sdfPrimitive(float kind, float3 p, float4 size)
{
    if (kind < 0.5) return sdfSphere(p, size.x);
    if (kind < 1.5) return sdfBox(p, size.xyz, size.w);
    if (kind < 2.5) return sdfCapsule(p, size.x, size.y);
    if (kind < 3.5) return sdfCylinder(p, size.x, size.y, size.w);
    if (kind < 4.5) return sdfTorus(p, size.x, size.y);
    return sdfPlane(p);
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
    return float3(0.0, 1.0, 0.0);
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
