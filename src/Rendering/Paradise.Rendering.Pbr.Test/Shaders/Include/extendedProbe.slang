// Reads the extended material's bindings back from the fragment stage (ExtendedMaterialTests): the one procParams.y
// names, at the fragment's coordinate through its own transform, against the value baseColorFactor holds. The stock
// shading reads none of them yet.
#ifndef EXTENDED_PROBE_SLANG
#define EXTENDED_PROBE_SLANG

#include "Common/pbrCore.slang"

float4 extendedProbeValue(int slot, float2 uv)
{
    switch (slot)
    {
        case 0: return materialClearcoatTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.clearcoatUv, uv), 0.0);
        case 1: return materialClearcoatNormalTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.clearcoatNormalUv, uv), 0.0);
        case 2: return materialSheenTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.sheenUv, uv), 0.0);
        case 3: return materialAnisotropyTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.anisotropyUv, uv), 0.0);
        case 4: return materialSpecularTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.specularUv, uv), 0.0);
        case 5: return materialIridescenceTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.iridescenceUv, uv), 0.0);
        case 6: return materialTransmissionTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.transmissionUv, uv), 0.0);
        case 7: return materialDetailColorTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.detailUv, uv), 0.0);
        case 8: return materialDetailNormalTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.detailUv, uv), 0.0);
        case 9: return materialHeightTexture.SampleLevel(baseColorSampler, transformUv(materialExtended.heightUv, uv), 0.0);
        case 10: return float4(materialExtended.detailColorStrength, materialExtended.detailNormalStrength,
            materialExtended.heightScale, float(materialExtended.heightSteps));
        default: return float4(float(materialExtended.triplanar), materialExtended.triplanarScale,
            materialExtended.triplanarSharpness, float(materialExtended.textures));
    }
}

/// Green where the binding holds what the test expects, red where it does not.
float3 extendedProbe(FragmentInput input)
{
    float4 difference = abs(extendedProbeValue(int(material.procParams.y + 0.5), input.texcoord) - material.baseColorFactor);
    return all(difference < float4(0.003, 0.003, 0.003, 0.003)) ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
}

float4 extendedProbeColor(FragmentInput input) { return float4(extendedProbe(input), 1.0); }

#endif // EXTENDED_PROBE_SLANG
