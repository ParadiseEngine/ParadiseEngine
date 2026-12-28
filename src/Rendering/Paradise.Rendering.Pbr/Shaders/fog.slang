#include "Common/fogMedium.slang"

[[vk::binding(0, 0)]] Texture2D<float4> sourceColor;
[[vk::binding(1, 0)]] SamplerState sourceSampler;
[[vk::binding(2, 0)]] Texture2D<float> captureDepthTexture;

// The volumes of a pixel's tile whose clipped intervals its march keeps; a tile that sees more clips the rest at
// each step. 16 was every volume a scene could hold before #621.
static const uint KeptIntervals = 16;

struct Varyings
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};
[shader("vertex")]
Varyings vertexMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2 - 1, 0, 1);
    output.uv = float2(p.x, 1 - p.y);
    return output;
}
// The unnormalized local direction keeps intersection distances in world metres.
float2 volumeInterval(FogVolume volume, float3 origin, float3 direction, float start, float end)
{
    float3 o = mul(volume.inverseTransform, float4(origin, 1)).xyz;
    float3 d = mul(volume.inverseTransform, float4(direction, 0)).xyz;
    float entry = start;
    float exit = end;
    for (int axis = 0; axis < 3; axis++)
    {
        if (d[axis] == 0)
        {
            if (abs(o[axis]) > 0.5) return float2(0);
        }
        else
        {
            float a = (-0.5 - o[axis]) / d[axis];
            float b = (0.5 - o[axis]) / d[axis];
            entry = max(entry, min(a, b));
            exit = min(exit, max(a, b));
        }
    }
    return float2(entry, max(entry, exit));
}
[shader("fragment")]
float4 fragmentMain(Varyings input) : SV_Target
{
    float4 color = sourceColor.SampleLevel(sourceSampler, input.uv, 0);
    float depth = captureDepthTexture.Load(int3(int2(input.position.xy), 0));
    float2 ndc = input.uv * float2(2, -2) + float2(-1, 1);
    float4 nearPoint = mul(frame.invViewProj, float4(ndc, 1, 1));
    float4 farPoint = mul(frame.invViewProj, float4(ndc, 0.5, 1));
    nearPoint.xyz /= nearPoint.w;
    farPoint.xyz /= farPoint.w;
    // A finite interior point also supports projections with an infinite far plane.
    float3 origin = fog.albedo.w > 0.5 ? frame.cameraPos.xyz : nearPoint.xyz;
    float3 ray = farPoint.xyz - origin;
    float rayLength = length(ray);
    if (rayLength <= 0.00001) return color;
    float3 direction = ray / rayLength;
    float distance = fog.heightDistance.w;
    if (depth > 0)
    {
        float4 surface = mul(frame.invViewProj, float4(ndc, depth, 1));
        distance = min(length(surface.xyz / surface.w - origin), distance);
    }
    float start = min(fog.heightDistance.z, distance);
    // Only the stretch above the floor holds fog; stepping just that keeps every step in it.
    if (fog.floor.y > 0.5)
    {
        float floorHeight = fog.floor.x;
        float crossing = direction.y != 0 ? (floorHeight - origin.y) / direction.y : -1;
        if (origin.y < floorHeight)
        {
            if (direction.y <= 0) return color;
            start = max(start, crossing);
        }
        else if (direction.y < 0)
            distance = min(distance, crossing);
    }
    if (distance <= start) return color;
    // The volumes this pixel's ray can cross at any depth, lowest slot first: those binned to its screen tile, or
    // every volume where the frame binned none. A volume left out overlaps no step, and added nothing.
    SlotSet rest = everySlot((uint)fog.scattering.w);
    if (fog.volumeRecords != 0u)
        rest = slotRecord(fog.volumeRecords + tileAt(input.position.xy), fog.volumeLists != 0u);
    float2 intervals[KeptIntervals];
    uint kept[KeptIntervals];
    uint keptCount = 0;
    while (keptCount < KeptIntervals)
    {
        uint slot;
        if (!rest.next(slot)) break;
        kept[keptCount] = slot;
        intervals[keptCount] = volumeInterval(fogVolumes[slot], origin, direction, start, distance);
        keptCount++;
    }
    int steps = (int)fog.scattering.x;
    float stepLength = (distance - start) / steps;
    float transmission = 1;
    float3 scattered = float3(0);
    for (int step = 0; step < steps; step++)
    {
        float3 position = origin + direction * (start + (step + 0.5) * stepLength);
        float density = heightFogDensity(position);
        float3 albedoDensity = fog.albedo.rgb * density;
        float segmentStart = start + step * stepLength;
        for (uint volume = 0; volume < keptCount; volume++)
        {
            FogVolume local = fogVolumes[kept[volume]];
            float overlap = max(0, min(segmentStart + stepLength, intervals[volume].y)
                - max(segmentStart, intervals[volume].x));
            float localDensity = local.albedoDensity.w * (overlap / stepLength);
            density += localDensity;
            albedoDensity += local.albedoDensity.rgb * localDensity;
        }
        SlotSet unkept = rest;
        uint slot;
        while (unkept.next(slot))
        {
            FogVolume local = fogVolumes[slot];
            float2 interval = volumeInterval(local, origin, direction, start, distance);
            float overlap = max(0, min(segmentStart + stepLength, interval.y) - max(segmentStart, interval.x));
            float localDensity = local.albedoDensity.w * (overlap / stepLength);
            density += localDensity;
            albedoDensity += local.albedoDensity.rgb * localDensity;
        }
        float segmentTransmission = exp(-density * stepLength);
        float3 source = fog.colorDensity.rgb;
        if (fog.scattering.z > 0.5 && density > 0.000001)
            source += albedoDensity / density * incidentLight(position, direction, input.position.xy);
        scattered += transmission * (1 - segmentTransmission) * source;
        transmission *= segmentTransmission;
        if (transmission < 0.001) break;
    }
    return float4(color.rgb * transmission + scattered, color.a);
}
