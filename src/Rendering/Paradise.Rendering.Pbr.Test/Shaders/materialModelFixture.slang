// Evaluates Common/materialModels.slang at points a test chooses, one a thread, for MaterialModelTests to
// compare with the same formulas in C#; and integrates a coated surface over the hemisphere of a white
// furnace.
#include "Common/materialModels.slang"

struct ModelPoint
{
    float NdotL;
    float NdotV;
    float NdotH;
    float roughness;
    float3 specularColor;
    float specular;
    float ior;
    float clearcoat;
    float pad0;
    float pad1;
};

struct ModelResult
{
    float3 f0;
    float coatWeight;
    float lobe;
    float furnace; // what the coat's lobe reflects of uniform light 1, before its weight
    float pad0;
    float pad1;
};

[[vk::binding(0, 0)]]
StructuredBuffer<ModelPoint> points;

[[vk::binding(1, 0)]]
RWStructuredBuffer<ModelResult> results;

/// The integral of D * V * NdotL over the hemisphere, by the midpoint rule over half vectors: uniform in
/// azimuth, and in the GGX distribution's own cumulative over the polar angle, where a smooth lobe is.
float furnaceOf(float NdotV, float roughness)
{
    const int Polar = 64;
    const int Azimuth = 64;
    float3 V = float3(sqrt(1.0 - NdotV * NdotV), 0.0, NdotV);
    float a2 = roughness * roughness * roughness * roughness;
    float sum = 0.0;
    for (int i = 0; i < Polar; i++)
    {
        float u = (float(i) + 0.5) / float(Polar);
        float cosH2 = (1.0 - u) / (1.0 + (a2 - 1.0) * u);
        float cosH = sqrt(cosH2);
        float sinH = sqrt(max(1.0 - cosH2, 0.0));
        for (int j = 0; j < Azimuth; j++)
        {
            float phi = 6.2831853 * (float(j) + 0.5) / float(Azimuth);
            float3 H = float3(sinH * cos(phi), sinH * sin(phi), cosH);
            float VdotH = dot(V, H);
            float NdotL = 2.0 * VdotH * H.z - V.z;
            if (VdotH <= 0.0 || NdotL <= 0.0) continue;
            // The density of L is D * NdotH / (4 * VdotH), so its D cancels the lobe's where the peak is not cut.
            float d = cosH2 * (a2 - 1.0) + 1.0;
            float piD = a2 / (d * d);
            sum += ggxLobe(NdotL, NdotV, cosH, roughness) / piD * NdotL * 4.0 * VdotH / cosH;
        }
    }
    return sum / float(Polar * Azimuth);
}

[shader("compute")]
[numthreads(1, 1, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    ModelPoint p = points[id.x];
    ModelResult r;
    r.f0 = dielectricF0(p.ior, p.specular, p.specularColor);
    r.coatWeight = clearcoatWeight(p.clearcoat, p.NdotV);
    r.lobe = ggxLobe(p.NdotL, p.NdotV, p.NdotH, p.roughness);
    r.furnace = furnaceOf(p.NdotV, p.roughness);
    r.pad0 = 0.0;
    r.pad1 = 0.0;
    results[id.x] = r;
}
