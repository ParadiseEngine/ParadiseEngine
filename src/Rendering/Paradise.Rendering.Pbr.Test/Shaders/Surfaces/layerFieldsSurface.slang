// A surface shader that sets each of the glTF material extensions' fields the lighting reads, on a
// material that uses none (LayeredMaterialTests).
#include "Common/surfaceShader.slang"

struct LayerFields
{
    float3 specularColor;
    float  specular;
    float  ior;
    float  clearcoat;
    float  clearcoatRoughness;
    float  clearcoatTilt; // radians the coat's normal leans from the geometric one, about the tangent
};

[[vk::binding(7, 2)]]
ConstantBuffer<LayerFields> layerFields;

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.specularColor = layerFields.specularColor;
    s.specular = layerFields.specular;
    s.ior = layerFields.ior;
    s.clearcoat = layerFields.clearcoat;
    s.clearcoatRoughness = layerFields.clearcoatRoughness;
    if (layerFields.clearcoatTilt != 0.0)
    {
        float3 bitangent = cross(s.clearcoatNormal, normalize(input.worldTangent.xyz));
        s.clearcoatNormal = normalize(s.clearcoatNormal * cos(layerFields.clearcoatTilt) + bitangent * sin(layerFields.clearcoatTilt));
    }
}
