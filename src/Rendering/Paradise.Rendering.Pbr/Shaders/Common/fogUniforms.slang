// Fog settings shared by the per-pixel march (fog.slang) and the froxel passes (fogScatter,
// fogAccumulate, fogApply).
#ifndef PARADISE_FOG_UNIFORMS_SLANG
#define PARADISE_FOG_UNIFORMS_SLANG

struct FogUniforms
{
    float4 colorDensity;
    float4 heightDistance; // base height, falloff, start distance, max distance
    float4 scattering; // steps, anisotropy, direct-light enabled, local-volume count
    float4 albedo; // rgb: albedo, w: perspective flag
    float4 floor; // x: height below which the medium holds no fog, y: enabled
    float4 froxels; // xyz: grid cells, w: weight of the reprojected history (0 without one)
    float4 jitter; // xyz: where in its cell each froxel samples this frame, in [0, 1)
    float4 screen; // xy: target size in pixels, z: previous frame's perspective flag
    float4 cameraPos; // xyz: the perspective ray origin
    float4 previousCameraPos;
    float4x4 invViewProj;
    float4x4 previousViewProj;
    float4x4 previousInvViewProj;
    // The local volumes' sets in froxelLights (Common/froxelLights.slang, #621), read by the programs that walk the
    // volumes: the record of the first set, zero where the frame binned none and every volume is walked. The sets
    // are a froxel's in a frame that integrates in froxels and a screen tile's in one that marches.
    uint volumeRecords;
    uint volumeLists; // nonzero where a volume set may hold a list: the frame has volumes past the masks
};

[[vk::binding(3, 0)]] ConstantBuffer<FogUniforms> fog;

struct FogRay
{
    float3 origin;
    float3 direction;
};

// Reversed Z puts the near plane at NDC z 1; z 0.5 is a finite interior point even when the far
// plane is at infinity. Orthographic rays start on the near plane, perspective ones at the eye.
FogRay fogRay(float4x4 invViewProj, float2 uv, bool perspective, float3 eye)
{
    float2 ndc = uv * float2(2, -2) + float2(-1, 1);
    float4 nearPoint = mul(invViewProj, float4(ndc, 1, 1));
    float4 farPoint = mul(invViewProj, float4(ndc, 0.5, 1));
    FogRay ray;
    ray.origin = perspective ? eye : nearPoint.xyz / nearPoint.w;
    ray.direction = normalize(farPoint.xyz / farPoint.w - ray.origin);
    return ray;
}

// Froxel slices span StartDistance..MaxDistance along each ray, not the camera's near..far, and
// crowd toward the start (distance = start + range * s^2): a froxel widens with distance, so the
// thinnest slices go where cells are narrowest.
float fogSliceDistance(float slice)
{
    return fog.heightDistance.z + (fog.heightDistance.w - fog.heightDistance.z) * slice * slice;
}

float fogSliceCoordinate(float distance)
{
    float range = max(fog.heightDistance.w - fog.heightDistance.z, 1e-6);
    return sqrt(saturate((distance - fog.heightDistance.z) / range));
}

#endif // PARADISE_FOG_UNIFORMS_SLANG
