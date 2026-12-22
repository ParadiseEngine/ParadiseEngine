// The packed shapes and the field they fold into, for game shaders that sample a scene's field
// on the GPU: baking splats or meshes, particle collision, queries in bulk. It is the GPU twin of
// SdfField: upload SdfField.Shapes as the sdfShapes buffer and sdfFieldDistance, sdfFieldSurface
// and sdfFieldNormal return what SdfField.Distance, Sample and Normal return on the CPU, folding
// the whole list in order with the same bounding-sphere skip.
//
// The renderer's own passes include this through sdfField.slang, which adds per-ray shape
// selection and the frame uniforms. A program that binds the shapes elsewhere than (1, 0) defines
// SDF_SHAPES_BINDING and SDF_SHAPES_SPACE before including this.
#ifndef PARADISE_SDF_SHAPES_SLANG
#define PARADISE_SDF_SHAPES_SLANG

#include "sdf.slang"

#ifndef SDF_SHAPES_BINDING
#define SDF_SHAPES_BINDING 1
#endif
#ifndef SDF_SHAPES_SPACE
#define SDF_SHAPES_SPACE 0
#endif

// SdfShapeGpu in C#, generated from this; SdfUniformLayout.ValidateShapes checks a game's program against it.
struct SdfShape
{
    float4x4 worldToLocal;
    float4 size;             // kind-specific local dimensions
    float4 params;           // x kind, y operation, z smoothness, w uniform scale
    float4 bounds;           // xyz world center, w conservative world radius
    float4 albedoRoughness;  // rgb linear albedo, a roughness
    float4 emissiveMetallic; // rgb linear emission, a metallic
    float4 cull;             // x: distance past the bounds within which a ray still selects the shape, y: 1 always selected
};

struct SdfSurface
{
    float3 albedo;
    float roughness;
    float3 emissive;
    float metallic;
};

[[vk::binding(SDF_SHAPES_BINDING, SDF_SHAPES_SPACE)]] StructuredBuffer<SdfShape> sdfShapes;

// A union cannot change the result while the shape's bounding sphere is farther than the
// accumulated distance plus the blend radius; other operations always evaluate.
bool sdfCanSkip(int index, float3 p, float accumulated, float smoothness)
{
    if (sdfShapes[index].params.y > 0.5) return false;
    float4 bounds = sdfShapes[index].bounds;
    return length(p - bounds.xyz) - bounds.w >= accumulated + smoothness;
}

float sdfEvaluate(int index, float3 p)
{
    float3 local = mul(sdfShapes[index].worldToLocal, float4(p, 1.0)).xyz;
    float4 params = sdfShapes[index].params;
    return sdfPrimitive(params.x, local, sdfShapes[index].size) * params.w;
}

// The signed distance from p to the surface of the first count shapes; SdfField.Distance.
float sdfFieldDistance(float3 p, int count)
{
    float accumulated = SDF_FAR;
    for (int i = 0; i < count; i++)
    {
        float4 params = sdfShapes[i].params;
        if (sdfCanSkip(i, p, accumulated, params.z)) continue;
        float weight;
        accumulated = sdfCombine(params.y, accumulated, sdfEvaluate(i, p), params.z, weight);
    }
    return accumulated;
}

// The signed distance and the blended material at p; SdfField.Sample.
float sdfFieldSurface(float3 p, int count, out SdfSurface surface)
{
    float accumulated = SDF_FAR;
    float4 albedoRoughness = float4(0.0, 0.0, 0.0, 0.0);
    float4 emissiveMetallic = float4(0.0, 0.0, 0.0, 0.0);
    for (int i = 0; i < count; i++)
    {
        float4 params = sdfShapes[i].params;
        if (sdfCanSkip(i, p, accumulated, params.z)) continue;
        float weight;
        accumulated = sdfCombine(params.y, accumulated, sdfEvaluate(i, p), params.z, weight);
        albedoRoughness = albedoRoughness * (1.0 - weight) + sdfShapes[i].albedoRoughness * weight;
        emissiveMetallic = emissiveMetallic * (1.0 - weight) + sdfShapes[i].emissiveMetallic * weight;
    }
    surface.albedo = albedoRoughness.rgb;
    surface.roughness = albedoRoughness.a;
    surface.emissive = emissiveMetallic.rgb;
    surface.metallic = emissiveMetallic.a;
    return accumulated;
}

// The field's unit gradient at p from four tetrahedral taps; SdfField.Normal.
float3 sdfFieldNormal(float3 p, int count, float epsilon)
{
    const float3 a = float3(1.0, -1.0, -1.0);
    const float3 b = float3(-1.0, -1.0, 1.0);
    const float3 c = float3(-1.0, 1.0, -1.0);
    const float3 d = float3(1.0, 1.0, 1.0);
    float3 gradient = a * sdfFieldDistance(p + a * epsilon, count) + b * sdfFieldDistance(p + b * epsilon, count)
        + c * sdfFieldDistance(p + c * epsilon, count) + d * sdfFieldDistance(p + d * epsilon, count);
    float len = length(gradient);
    return len > 0.0 ? gradient / len : float3(0.0, 1.0, 0.0);
}

#endif // PARADISE_SDF_SHAPES_SLANG
