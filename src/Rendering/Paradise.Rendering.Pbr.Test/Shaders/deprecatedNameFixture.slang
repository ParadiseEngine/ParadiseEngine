// deprecatedNameFixture.slang: a game shader written against shader API 3, which still reads the
// light masks #553 replaced with lists. API 4 keeps them as deprecated shims (SHADER_API.md), so it
// compiles with a warning naming each replacement; fragmentReplacement reads the same sets through
// the replacements. ShaderApiTests.cs checks that the two draw the same image, and
// tools/slang/test_shader_diagnostics.py that the build warns at each old name.
#include "Common/pbrCore.slang"

// The light sets made visible in the emissive: the directional and live slots, and the point and
// spot lights of the fragment's froxel, each set by which slots it holds.
float3 lightSetTint(uint4 lightSet, uint2 froxelSet)
{
    float directional = float(lightSet.x) + float(lightSet.y) * 4096.0;
    float live = float(lightSet.z) + float(lightSet.w) * 4096.0;
    float froxel = float(froxelSet.x) + float(froxelSet.y) * 4096.0;
    return float3(frac(directional * 0.37), frac(live * 0.11), frac(froxel * 0.23)) * 0.2;
}

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    uint2 froxelSet = uint2(0u, 0u);
    if (frame.clusterParams.x >= 1.0)
    {
        // The froxel lookup an API 3 shader made itself.
        int tilesX = (int)frame.clusterParams.x;
        int tilesY = (int)frame.clusterParams.y;
        int zSlices = (int)frame.clusterParams.z;
        int tileX = clamp((int)(input.position.x / 32.0), 0, tilesX - 1);
        int tileY = clamp((int)(input.position.y / 32.0), 0, tilesY - 1);
        float nearZ = frame.cameraForward.w;
        float viewZ = max(dot(input.worldPos - frame.cameraPos.xyz, frame.cameraForward.xyz), nearZ);
        int slice = clamp((int)(log(viewZ / nearZ) / log(frame.clusterParams.w / nearZ) * (float)zSlices), 0, zSlices - 1);
        int froxel = ((slice * tilesY + tileY) * tilesX + tileX) * 2;
        froxelSet = uint2(clusterMasks[froxel], clusterMasks[froxel + 1]);
    }
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += lightSetTint(frame.lightMasks, froxelSet);
    return shadeSurface(input, surface);
}

uint2 withSlot(uint2 set, uint slot)
{
    if (slot < 32u) set.x |= 1u << slot;
    else if (slot < 64u) set.y |= 1u << (slot - 32u);
    return set;
}

[shader("fragment")]
float4 fragmentReplacement(FragmentInput input) : SV_Target
{
    uint2 directional = uint2(0u, 0u);
    uint2 live = uint2(0u, 0u);
    uint2 froxelSet = uint2(0u, 0u);
    for (int i = 0; i < sceneLightCount(); i++)
    {
        live = withSlot(live, (uint)i);
        if (sceneLight(i).positionAndType.w < 0.5) directional = withSlot(directional, (uint)i);
    }
    if (frame.clusterParams.x >= 1.0)
    {
        // A froxel's list holds the directional lights too; its mask held only the point and spot ones.
        float viewZ = max(dot(input.worldPos - frame.cameraPos.xyz, frame.cameraForward.xyz), frame.cameraForward.w);
        uint froxel = froxelAt(input.position.xy, viewZ);
        for (uint n = 0; n < froxelLightCount(froxel); n++)
            if (sceneLight((int)froxelLight(froxel, n)).positionAndType.w > 0.5) froxelSet = withSlot(froxelSet, froxelLight(froxel, n));
    }
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += lightSetTint(uint4(directional, live), froxelSet);
    return shadeSurface(input, surface);
}
