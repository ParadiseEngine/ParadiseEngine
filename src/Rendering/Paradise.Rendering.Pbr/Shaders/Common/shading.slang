// PBR lighting and tone math. shadePbrCore accepts a resolved normal and material factors, allowing
// custom surfaces to use stock lighting independently of surface.slang sampling.
#ifndef PARADISE_PBR_SHADING_SLANG
#define PARADISE_PBR_SHADING_SLANG

#include "uniforms.slang"
#include "decals.slang"
#include "probes.slang"
#include "tonemapping.slang"

// The shading of the glTF material extensions from their factors (#579). Only a program compiled with
// PARADISE_PBR_LAYERED_MATERIAL has it: as branches in the base programs it cost every material without
// an extension 1-2% of the scene pass on the Vulkan backend and 4-6% on Dawn, so the programs compiled
// without it stay exactly what they were. It adds no binding.
#ifdef PARADISE_PBR_LAYERED_MATERIAL
#include "materialModels.slang"

/// What the extensions add to a surface: PbrSurface's fields of the same names.
struct PbrLayers
{
    float  specular;
    float3 specularColor;
    float  ior;
    float  clearcoat;
    float  clearcoatRoughness;
    float3 clearcoatNormal;
    float3 sheenColor;
    float  sheenRoughness;
    float  anisotropy;
    float2 anisotropyDirection;
    float  iridescence;
    float  iridescenceIor;
    float  iridescenceThickness;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // KHR_materials_diffuse_transmission, in the translucent variants alone (Common/material.slang).
    float  diffuseTransmission;
    float3 diffuseTransmissionColor;

    bool isTranslucent() { return diffuseTransmission > 0.0; }
#endif

    // The coated variant leaves these three lobes out: what they keep live across the light loop costs a
    // material without them too (docs/development/rendering.md, layered materials).
#ifdef PARADISE_PBR_COATED_MATERIAL
    [ForceInline] bool hasSheen() { return false; }
    [ForceInline] bool isAnisotropic() { return false; }
    [ForceInline] bool isIridescent() { return false; }
#else
    bool hasSheen() { return any(sheenColor > float3(0.0, 0.0, 0.0)); }
    bool isAnisotropic() { return anisotropy > 0.0; }
    bool isIridescent() { return iridescence > 0.0; }
#endif

    /// Whether the dielectric reflectance is another than glTF's default, the 0.04 of an IOR of 1.5.
    bool hasDielectric() { return ior != 1.5 || specular != 1.0 || any(specularColor != float3(1.0, 1.0, 1.0)); }
};

/// The layers of the material's own factors, which hold glTF's defaults for an extension it does not use.
PbrLayers materialLayers(FragmentInput input)
{
    PbrLayers layers;
    layers.specular = materialUniforms().specularFactor;
    layers.specularColor = materialUniforms().specularColorFactor;
    layers.ior = materialUniforms().ior;
    layers.clearcoat = materialUniforms().clearcoatFactor;
    layers.clearcoatRoughness = materialUniforms().clearcoatRoughnessFactor;
    layers.clearcoatNormal = normalize(input.isFrontFace ? input.worldNormal : -input.worldNormal);
    layers.sheenColor = materialUniforms().sheenColorFactor;
    layers.sheenRoughness = materialUniforms().sheenRoughnessFactor;
    layers.anisotropy = materialUniforms().anisotropyStrength;
    layers.anisotropyDirection = float2(cos(materialUniforms().anisotropyRotation), sin(materialUniforms().anisotropyRotation));
    layers.iridescence = materialUniforms().iridescenceFactor;
    layers.iridescenceIor = materialUniforms().iridescenceIor;
    // Without a thickness texture, the maximum: KHR_materials_iridescence.
    layers.iridescenceThickness = materialUniforms().iridescenceThicknessMaximum;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // The translucent variants' own block has no accessor, since no record holds it: they compile bound only
    // (Common/material.slang).
    layers.diffuseTransmission = materialDiffuseTransmission.factor;
    layers.diffuseTransmissionColor = materialDiffuseTransmission.colorFactor;
#endif
    return layers;
}

/// What the lighting works out of the layers once a fragment, for every light.
struct PbrLayerTerms
{
    // The direction an anisotropic surface is rough along, unit, in the shading plane. The one across it is
    // worked out where it is read, which is cheaper than keeping it over the lights.
    float3 anisotropicT;
    float3 iridescentFresnel; // the thin film's reflectance at the view angle
    float  sheenScale;        // what the sheen leaves the layers under it at the view angle
};
#endif

// --- PBR helper functions ---
// GGX/Trowbridge-Reitz NDF from a precomputed (possibly size_A-widened) NdotH.
float distributionGGXFromNdotH(float NdotH, float roughness)
{
    float a = roughness * roughness;
    float a2 = a * a;
    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    denom = PI * denom * denom;
    return a2 / max(denom, 0.0001);
}

float glassFresnel(float3 N, float3 V)
{
    float viewFacing = max(dot(N, V), 0.0);
    return pow(saturate(1.0 - viewFacing), 5.0);
}

// Environment BRDF (scale, bias): sampled from the CPU-baked DFG table (see dfgLut).
// specular = F0·scale + f90·bias; the F0=1 response for energy compensation is scale + bias.
float2 envBrdfAb(float roughness, float NdotV)
{
    // Both terms are bounded by 1 (a lossless split sum). The table's grazing column divides by
    // NdotV and is stored in fp16, so a silhouette pixel could read infinity here — and one
    // infinite pixel through the bloom chain is a white frame.
    return saturate(dfgLut.SampleLevel(skySpecularSampler, float2(NdotV, roughness), 0.0).rg);
}

// Filament/Godot multiscatter energy compensation: single-scatter GGX loses energy at high
// roughness; metals (large F0) recover it multiplicatively. env is the sum of our DFG table's
// scale and bias channels, giving the F0=1 split-sum response. Applied to BOTH the direct specular lobe and the sky-reflection specular, exactly
// where Godot applies it (scene_forward_clustered.glsl).
float3 energyCompensation(float3 F0, float env)
{
    return 1.0 + F0 * (1.0 / max(env, 1e-3) - 1.0);
}

/// What the reflection of a surface of reflectance `F0` and `f90` returns of uniform light at this view and roughness, at
/// most 1: the environment's split sum (`ab`, envBrdfAb) with the energy compensation. It is what a dielectric's diffuse
/// loses to its reflection (#593), which depends on the view and the roughness and on no light: one read of the table a
/// fragment, the one the reflection already makes.
float reflectionAlbedo(float F0, float f90, float2 ab)
{
    return saturate((1.0 + F0 * (1.0 / max(ab.x + ab.y, 1e-3) - 1.0)) * (F0 * ab.x + f90 * ab.y));
}

float3 applyGlassResponse(float3 litColor, float3 baseColor, float fresnel)
{
    float3 surfaceTint = baseColor * (0.025 + fresnel * 0.08);
    float3 reflectedEdge = float3(0.72, 0.88, 0.82) * fresnel * 0.09;
    return litColor * (0.20 + fresnel * 0.30) + surfaceTint + reflectedEdge;
}

#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
/// How fast a translucent surface's light fades once the light has left that side of the surface itself: gone 1/16 of a
/// cosine, 3.6 degrees, past the light's edge. A step there would show as a line across a normal-mapped surface.
static const float TranslucentSideFade = 16.0;
#endif

float3 evaluateDirectLight(
    SceneLight light,
    int lightIndex,
    float3 worldPos,
    float3 N,
    float3 geoN,
    float3 V,
    float3 F0,
    float3 baseColor,
    float metallic,
    float roughness,
    float3 energyComp,
    float reflected, // reflectionAlbedo of the dielectric share
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    float f90,
    PbrLayers layers,
    PbrLayerTerms terms,
    inout float3 coatLight, // what the light gives the clear coat, before the coat's weight
#endif
    float2 fragCoord)
{
    float3 L = float3(0.0, 1.0, 0.0);
    float attenuation = 1.0;
    if (light.positionAndType.w < 0.5)
    {
        L = normalize(light.directionAndRange.xyz);
    }
    else
    {
        float3 lightVector = light.positionAndType.xyz - worldPos;
        float distanceToLight = length(lightVector);
        L = lightVector / max(distanceToLight, 0.0001);
        attenuation = getDistanceAttenuation(distanceToLight, light.directionAndRange.w, light.shadowAtlas.x);
        if (light.positionAndType.w > 1.5)
        {
            attenuation *= getSpotAttenuation(light, L);
        }
    }

    // Godot size_A widens lighting cosines by physical light size. Directional lights precompute
    // 1-cos(angle); point/spot use max(1-1/sqrt(1+(radius/distance)^2),0).
    float sizeA = 0.0;
    if (light.positionAndType.w < 0.5)
    {
        sizeA = light.sizeParams.x;
    }
    else if (light.sizeParams.x > 0.0)
    {
        float t = light.sizeParams.x / max(length(light.positionAndType.xyz - worldPos), 0.001);
        sizeA = max(1.0 - 1.0 / sqrt(1.0 + t * t), 0.0);
    }

    float NdotL = saturate(min(sizeA + dot(N, L), 1.0));
    // Nothing of the light reaches this point: the sum below is zero whatever the BRDF and the
    // shadows say, so skip both shadow lookups (#506 item 2).
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    // A coat's normal is its own, so a light may reach it alone.
    float coatNdotL = layers.clearcoat > 0.0 ? saturate(min(sizeA + dot(layers.clearcoatNormal, L), 1.0)) : 0.0;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // So may one behind a surface that lets light through: the diffuse lobe's cosine about the flipped normal.
    // Which side of such a surface a light is on is the surface's own to say and not a normal map's: the shadow below is
    // read on that side, so the surface's own shadow no longer hides a light that the map alone turns to the other side.
    // Each side's light fades out past the light's edge, where a normal without a map has none left.
    float lightSide = dot(geoN, L);
    bool translucent = layers.isTranslucent();
    float frontSide = translucent ? saturate(1.0 + (sizeA + lightSide) * TranslucentSideFade) : 1.0;
    float backNdotL = translucent
        ? saturate(min(sizeA - dot(N, L), 1.0)) * saturate(1.0 + (sizeA - lightSide) * TranslucentSideFade) : 0.0;
    if (attenuation <= 0.0 || max(max(NdotL, coatNdotL) * frontSide, backNdotL) <= 0.0)
#else
    if (attenuation <= 0.0 || max(NdotL, coatNdotL) <= 0.0)
#endif
#else
    if (attenuation <= 0.0 || NdotL <= 0.0)
#endif
        return float3(0.0, 0.0, 0.0);
    float NdotV = max(dot(N, V), 0.0);
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // A light straight behind the view, which only a surface that lets light through is lit by, has no half vector.
    float3 halfSum = V + L;
    float3 H = dot(halfSum, halfSum) > 1e-8 ? normalize(halfSum) : N;
#else
    float3 H = normalize(V + L);
#endif
    // Match Godot's non-physical light units: Lambert omits 1/pi; specular retains pi scaled by
    // shadowAtlas.z. Recheck pixel parity before changing either scale.
    // GGX uses alpha=roughness^2, Hammon visibility 0.5/mix(2*NL*NV,NL+NV,alpha) (already includes
    // Smith and the denominator), and Schlick f90=clamp(dot(f0,16.67),metallic,1).
    float alphaGgx = roughness * roughness;
    float cNdotH = saturate(sizeA + dot(N, H));
    float D = distributionGGXFromNdotH(cNdotH, roughness);
    float Vis = saturate(0.5 / lerp(2.0 * NdotL * NdotV, NdotL + NdotV, alphaGgx));
    float LdotH = saturate(sizeA + dot(L, H));
#ifndef PARADISE_PBR_LAYERED_MATERIAL
    float f90 = clamp(dot(F0, float3(16.67, 16.67, 16.67)), metallic, 1.0);
#endif
    float m = 1.0 - LdotH;
    float m2 = m * m;
    float3 F = F0 + (f90 - F0) * (m2 * m2 * m);
    float specularAmount = light.shadowAtlas.z;
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    if (layers.isIridescent())
        F = lerp(F, terms.iridescentFresnel, layers.iridescence);
#endif
    // energyComp: Filament/Godot multiscatter compensation (computed once per fragment).
    float3 specular = D * Vis * F * (PI * specularAmount) * energyComp;
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    if (layers.isAnisotropic())
    {
        float3 anisotropicB = cross(N, terms.anisotropicT);
        // The light's size widened N.H above: H leans toward N by as much.
        float3 h = float3(dot(terms.anisotropicT, H), dot(anisotropicB, H), cNdotH);
        h.xy *= sqrt(max(1.0 - cNdotH * cNdotH, 0.0) / max(dot(h.xy, h.xy), 1e-12));
        float lobe = ggxAnisotropicLobe(
            float3(dot(terms.anisotropicT, L), dot(anisotropicB, L), NdotL),
            float3(dot(terms.anisotropicT, V), dot(anisotropicB, V), NdotV), h, roughness, layers.anisotropy);
        // The isotropic lobe above floors its denominator, which dims a smooth surface's highlight, and has another
        // visibility term: a strength fading to 0 passes from one to the other without a step.
        specular = lerp(specular, lobe * F * specularAmount * energyComp, saturate(layers.anisotropy * 20.0));
    }
#endif
    // The diffuse keeps what the dielectric's reflection does not return (#593): of this light, the share its
    // specular amount draws. Godot's Lambert has no such split, so a white dielectric returned more than it received.
    float3 diffuse = baseColor * ((1.0 - metallic) * (1.0 - reflected * saturate(specularAmount)));
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // KHR_materials_diffuse_transmission: the factor's share of the diffuse light crosses the surface, tinted, and the
    // rest is reflected. Both are shares of what the reflection leaves (#593): what crosses leaves by the view's side too.
    float3 transmitted = layers.diffuseTransmissionColor
        * ((1.0 - metallic) * (1.0 - reflected * saturate(specularAmount)) * layers.diffuseTransmission);
    diffuse *= 1.0 - layers.diffuseTransmission;
#endif
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    float3 sheen = float3(0.0, 0.0, 0.0);
    if (layers.hasSheen())
    {
        float scale = min(terms.sheenScale, 1.0 - max3(layers.sheenColor) * sheenAlbedo(NdotL, layers.sheenRoughness));
        diffuse *= scale;
        specular *= scale;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
        // What crosses leaves through the sheen on the view's side.
        transmitted *= terms.sheenScale;
#endif
        sheen = layers.sheenColor * (sheenLobe(NdotL, NdotV, cNdotH, layers.sheenRoughness) * specularAmount);
    }
#endif
    float3 radiance = light.colorAndIntensity.rgb * light.colorAndIntensity.w * attenuation;
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    // Summed before the shadow lookups, the hungriest part of the loop for registers, so that one color
    // stays live over them and not every lobe.
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // A light behind the surface adds what crosses and nothing of the lobes above: straight behind the view their half
    // vector has no direction, and what it makes of them must not reach the sum.
    float3 lit = transmitted * radiance * backNdotL;
    if (NdotL > 0.0)
        lit += (diffuse + specular + sheen) * radiance * (NdotL * frontSide);
#else
    float3 lit = (diffuse + specular + sheen) * radiance * NdotL;
#endif
    float3 coat = float3(0.0, 0.0, 0.0);
    if (coatNdotL > 0.0)
    {
        float lobe = ggxLobe(coatNdotL, max(dot(layers.clearcoatNormal, V), 0.0),
            saturate(sizeA + dot(layers.clearcoatNormal, H)), layers.clearcoatRoughness);
        coat = lobe * specularAmount * radiance * coatNdotL;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
        coat *= frontSide;
#endif
    }
#endif
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // A translucent surface reads the shadow on the light's side of it, as a front that faced the light does: lifted
    // along its own normal there, the lookup would land behind the surface, in the shadow it casts itself. The contact
    // shadow below marches the depth buffer from the visible side, and leaves a light behind the surface alone.
    float3 shadowN = translucent && lightSide < 0.0 ? -geoN : geoN;
    float shadow = sampleSceneLightShadow(light, lightIndex, worldPos, shadowN, L, fragCoord);
#else
    float shadow = sampleSceneLightShadow(light, lightIndex, worldPos, geoN, L, fragCoord);
#endif
    // Contact shadows cannot further darken a fully shadowed light.
    if (shadow > 0.0)
        shadow = min(shadow, sampleContactShadow(light, worldPos, geoN, L, fragCoord));
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    coatLight += coat * shadow;
    return lit * shadow;
#else
    return (diffuse + specular) * radiance * NdotL * shadow;
#endif
}

// Widen roughness based on how fast the shading normal changes across the screen.
// Where the normal varies quickly (high-frequency detail), the GGX highlight would
// alias into sparkle; raising roughness there keeps it stable.
float applySpecularAntiAliasing(float roughness, float3 N)
{
    float3 dNdx = ddx(N);
    float3 dNdy = ddy(N);
    float variance = frame.aaSettings.y * (dot(dNdx, dNdx) + dot(dNdy, dNdy));
    float kernelRoughness2 = min(2.0 * variance, frame.aaSettings.z);
    float alpha2 = saturate(roughness * roughness + kernelRoughness2);
    return sqrt(alpha2);
}

// Screen-space ambient occlusion from the depth pre-pass. A spiral of screen-space taps around the
// fragment; each reconstructs the neighbour's world position from its depth and occludes when it's
// within `radius` of the fragment and above its tangent plane. Returns a [0,1] AO multiplier
// applied to ambient only.
float computeSsao(float2 fragCoord, float3 worldPos, float3 N)
{
    float intensity = ssao.params.x;
    if (intensity <= 0.0) return 1.0; // SSAO disabled

    float radius = ssao.params.y;
    float bias = ssao.params.z;
    float power = max(ssao.params.w, 1e-3);
    float2 screenSize = ssao.screen.zw;

    float rot = frac(sin(dot(fragCoord, float2(12.9898, 78.233))) * 43758.5453) * 6.2831853;
    float cosr = cos(rot), sinr = sin(rot);
    // The screen search extent, in output pixels so that it covers the same part of the screen at any render scale; the world
    // distance below enforces correctness.
    float pixelRadius = 26.0 * radius * frame.aaSettings.w;

    // PbrSsao.Samples; a zero (a uniform written by an older host) keeps the historical 12.
    int samples = ssao.rtao.w >= 1.0 ? min((int)ssao.rtao.w, 32) : 12;
    float occlusion = 0.0;
    for (int i = 0; i < samples; i++)
    {
        float a = (float(i) + 0.5) / float(samples);
        float ang = a * 6.2831853 * 3.0;
        float2 dir = float2(cos(ang), sin(ang));
        float2 rdir = float2(dir.x * cosr - dir.y * sinr, dir.x * sinr + dir.y * cosr);
        int2 samplePix = int2(fragCoord + rdir * a * pixelRadius);
        if (samplePix.x < 0 || samplePix.y < 0 || samplePix.x >= (int)screenSize.x || samplePix.y >= (int)screenSize.y) continue;

        float4 p = prepassWorldPosition(samplePix, screenSize);
        if (p.w < 0.5) continue; // background (depth at the clear value)

        float3 diff = p.xyz - worldPos;
        float dist = length(diff);
        if (dist < 1e-3 || dist > radius) continue;

        float ndl = dot(N, diff / dist);
        if (ndl <= bias) continue;
        occlusion += ndl * (1.0 - dist / radius);
    }
    occlusion /= float(samples);
    return pow(saturate(1.0 - occlusion * intensity), power);
}

/// The part of the lighting path that takes screen-space derivatives: decals, then the roughness
/// the specular anti-aliasing widens. It runs for every fragment of a triangle, cut out or not,
/// so that the derivatives are defined.
void preparePbrSurface(FragmentInput input, inout float3 N, inout float4 baseColor,
                       inout float metallic, inout float roughness, inout float3 emissive)
{
    float3 decalGeoNormal = normalize(input.isFrontFace ? input.worldNormal : -input.worldNormal);
    applyDecals(input, decalGeoNormal, N, baseColor, metallic, roughness, emissive);
    roughness = applySpecularAntiAliasing(max(roughness, 0.04), N);
}

#ifdef PARADISE_PBR_LAYERED_MATERIAL
/// preparePbrSurface for the layers: decals lie under the coat, and leave it as it is.
void preparePbrLayers(inout PbrLayers layers)
{
    layers.clearcoatRoughness = max(layers.clearcoatRoughness, 0.04);
    // sheenAlbedo's range; a smoother sheen lies within four degrees of grazing.
    layers.sheenRoughness = clamp(layers.sheenRoughness, 0.07, 1.0);
    layers.sheenColor = saturate(layers.sheenColor);
    layers.anisotropy = saturate(layers.anisotropy);
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // Within 0 to 1 a surface returns no more than it receives: the two shares of the diffuse light sum to one.
    layers.diffuseTransmission = saturate(layers.diffuseTransmission);
    layers.diffuseTransmissionColor = saturate(layers.diffuseTransmissionColor);
#endif
    // By the material's bit, not the surface's value: WGSL takes derivatives only in uniform control
    // flow. A surface that coats a material without the extension keeps the roughness it set.
    if ((materialUniforms().extensions & MaterialClearcoat) != 0u)
        layers.clearcoatRoughness = applySpecularAntiAliasing(layers.clearcoatRoughness, layers.clearcoatNormal);
}

/// The layers' terms for a prepared surface. `F0` is the base layer's, under the film.
PbrLayerTerms pbrLayerTerms(FragmentInput input, float3 N, float3 V, float3 F0, inout PbrLayers layers)
{
    PbrLayerTerms terms;
    float NdotV = saturate(dot(N, V));
    terms.anisotropicT = float3(0.0, 0.0, 0.0);
    if (layers.isAnisotropic())
    {
        // sampleNormal's frame, about the shading normal; a mesh whose tangents are zero is isotropic.
        float3 T = input.worldTangent.xyz - N * dot(N, input.worldTangent.xyz);
        float2 direction = layers.anisotropyDirection;
        if (dot(T, T) < 1e-8 || dot(direction, direction) < 1e-8)
        {
            layers.anisotropy = 0.0;
        }
        else
        {
            T = normalize(T);
            terms.anisotropicT = normalize(T * direction.x + cross(N, T) * (input.worldTangent.w * direction.y));
        }
    }
    terms.iridescentFresnel = layers.isIridescent()
        ? iridescentFresnel(NdotV, layers.iridescenceIor, layers.iridescenceThickness, F0) : float3(0.0, 0.0, 0.0);
    terms.sheenScale = layers.hasSheen()
        ? 1.0 - max3(layers.sheenColor) * sheenAlbedo(NdotV, layers.sheenRoughness) : 1.0;
    return terms;
}

/// The sky's prefiltered radiance along a reflected direction, its sun included, as lightPbrSurface
/// looks it up for the base layer.
float3 skyReflection(float3 R, float roughness)
{
    float vHalf = (clamp(roughness, 0.0, 1.0) * 7.0 + 0.5) / 16.0;
    float3 prefiltered = skySpecularLut.SampleLevel(skySpecularSampler, float2(R.y * 0.5 + 0.5, vHalf), 0.0).rgb;
    if (frame.lightSets.sun != 0xffffffffu)
    {
        float cosToSun = dot(R, normalize(sceneLight((int)frame.lightSets.sun).directionAndRange.xyz));
        prefiltered += skySpecularLut.SampleLevel(skySpecularSampler,
            float2(cosToSun * 0.5 + 0.5, 0.5 + vHalf), 0.0).rgb * 4.0;
    }
    return prefiltered;
}

/// sampleProbeIrradiancePair with the clear coat's reflected direction in the same pass over the
/// probes: the weights are the base normal's, which the coat's differs from only by a normal map. A
/// pass of its own cost a coat another 1.0-1.6 ms at 1080p (RX 6900 XT, Dozen, every feature on).
/// In a translucent variant, the irradiance about the flipped normal too, for what the surface lets through: from the
/// same probes, those on the front's side, since the weights are the front's.
bool sampleProbeIrradianceLayered(float3 worldPos, float3 N, float3 R, float3 V, PbrLayers layers,
                                  out float3 irradianceN, out float3 irradianceR, out float3 irradianceCoat
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
                                  , out float3 irradianceBack
#endif
                                  )
{
    irradianceN = float3(0.0, 0.0, 0.0);
    irradianceR = float3(0.0, 0.0, 0.0);
    irradianceCoat = float3(0.0, 0.0, 0.0);
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    irradianceBack = float3(0.0, 0.0, 0.0);
#endif
    ProbeCell cell;
    if (!probeCell(worldPos, N, V, cell)) return false;
    bool coated = layers.clearcoat > 0.0;
    float2 octN = octEncode(N);
    float2 octR = octEncode(R);
    float2 octCoat = octEncode(reflect(-V, layers.clearcoatNormal));
    float3 sumN = float3(0.0, 0.0, 0.0);
    float3 sumR = float3(0.0, 0.0, 0.0);
    float3 sumCoat = float3(0.0, 0.0, 0.0);
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    bool translucent = layers.isTranslucent();
    float2 octBack = octEncode(-N);
    float3 sumBack = float3(0.0, 0.0, 0.0);
#endif
    float weightSum = 0.0;
    for (int corner = 0; corner < 8; corner++)
    {
        int3 coords;
        float weight = probeCornerWeight(cell, corner, worldPos, N, coords);
        if (weight < 0.0) continue;
        sumN += probeIrradianceAt(coords, octN) * weight;
        sumR += probeIrradianceAt(coords, octR) * weight;
        if (coated) sumCoat += probeIrradianceAt(coords, octCoat) * weight;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
        if (translucent) sumBack += probeIrradianceAt(coords, octBack) * weight;
#endif
        weightSum += weight;
    }
    if (weightSum <= 0.0) return false;
    float scale = probeVolume.params.x / weightSum;
    irradianceN = sumN * scale;
    irradianceR = sumR * scale;
    irradianceCoat = sumCoat * scale;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    irradianceBack = sumBack * scale;
#endif
    return true;
}

/// The environment the clear coat reflects, before the coat's weight: the probes (`probeReflected`) or
/// the sky, and the screen-space reflection over them. That pass traces about the prepass's normal, the
/// geometric one, whatever the roughness, so the coat takes from it by its own roughness.
float3 coatEnvironment(PbrLayers layers, float3 V, bool probeLit, float3 probeReflected, float4 ssr)
{
    float3 N = layers.clearcoatNormal;
    float3 reflected = float3(0.0, 0.0, 0.0);
    if (probeLit)
        reflected = probeReflected;
    else if (frame.aaSettings.x > 0.5)
        reflected = skyReflection(reflect(-V, N), layers.clearcoatRoughness);
    reflected = lerp(reflected, ssr.rgb, ssr.a * saturate(1.0 - layers.clearcoatRoughness / max(ssao.rtao.z, 1e-3)));
    float2 ab = envBrdfAb(layers.clearcoatRoughness, clamp(dot(N, V), 0.0001, 1.0));
    return reflected * saturate(ab.x + ab.y);
}
#endif

/// The lighting of a prepared surface (preparePbrSurface). It takes no implicit derivative, in
/// any of its lights, shadows, probes or reflections, so it may run under a per-fragment branch.
float4 lightPbrSurface(FragmentInput input, float3 N, float4 baseColor,
                       float metallic, float roughness, float occlusion, float3 emissive
#ifdef PARADISE_PBR_LAYERED_MATERIAL
                       , PbrLayers layers
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
                       , float transmission
#endif
#endif
                       )
{
    float3 V = normalize(frame.cameraPos.xyz - input.worldPos);
    // The GEOMETRIC normal, for the shadow-bias geometry only (see sampleSceneLightShadow):
    // the front-face-corrected vertex normal, independent of whatever normal map shaped N.
    float3 geoN = normalize(input.isFrontFace ? input.worldNormal : -input.worldNormal);

    // Dielectric F0 = 0.04, metallic F0 = albedo
    float3 F0 = lerp(float3(0.04, 0.04, 0.04), baseColor.rgb, metallic);
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    // The base programs' f90, one for the lights (evaluateDirectLight) and one for the environment. A
    // surface with a specular strength or an IOR of its own has the extensions' instead: the strength.
    float f90 = clamp(dot(F0, float3(16.67, 16.67, 16.67)), metallic, 1.0);
    float f90i = clamp(50.0 * F0.g, metallic, 1.0);
    // The reflectance of the surface's dielectric share, whose reflection its diffuse pays for (#593).
    float3 dielectricReflectance = float3(0.04, 0.04, 0.04);
    float dielectricF90 = 1.0;
    if (layers.hasDielectric())
    {
        dielectricReflectance = dielectricF0(layers.ior, layers.specular, layers.specularColor);
        dielectricF90 = layers.specular;
        F0 = lerp(dielectricReflectance, baseColor.rgb, metallic);
        f90 = lerp(layers.specular, 1.0, metallic);
        f90i = f90;
    }
    // The largest of its channels, as KHR_materials_specular has it.
    float dielectric = max3(dielectricReflectance);
    float3 coatLight = float3(0.0, 0.0, 0.0);
    PbrLayerTerms terms = pbrLayerTerms(input, N, V, F0, layers);
    // The lights take the film's reflectance itself, the environment the F0 that stands for it.
    float3 lightF0 = F0;
    if (layers.isIridescent())
    {
        float3 filmed = lerp(F0, schlickF0(terms.iridescentFresnel, saturate(dot(N, V))), layers.iridescence);
        // The film is worked out over the whole surface's F0, not over each share's. What it adds to that F0 it is
        // taken to add to the dielectric share's, channel by channel, which is exact where `metallic` is 0; and that
        // share reflects at least what a metal share reflecting everything would leave of the filmed F0, so that the
        // two shares together never return more than the surface receives.
        dielectric = saturate(max(max3(dielectricReflectance + (filmed - F0)),
            (max3(filmed) - metallic) / max(1.0 - metallic, 1e-3)));
        F0 = filmed;
    }
#endif

    // Filament/Godot multiscatter energy compensation, computed once per fragment from the
    // split-sum env BRDF (Godot: get_energy_compensation(f0, prefiltered_dfg(...).y)); it
    // multiplies every specular lobe — each direct light and the sky reflection.
    float2 envAb = envBrdfAb(roughness, clamp(dot(N, V), 0.0001, 1.0));
    float3 energyComp = energyCompensation(F0, envAb.x + envAb.y);
    // What the diffuse loses to the reflection (#593). A metal has no diffuse, so it is the dielectric share's: the
    // sum never exceeds what the surface receives.
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    float reflected = reflectionAlbedo(dielectric, dielectricF90, envAb);
#else
    float reflected = reflectionAlbedo(0.04, 1.0, envAb);
#endif

    // Direct lighting. Forward+: the lights of this fragment's froxel, the directional ones among
    // them. Without clustering (clusterParams.x < 1) every live slot shades. Lowest slot first
    // either way: the sum keeps scene order, so the image is the one a loop over every slot draws,
    // without that loop's cost per absent light.
    LightSet lights = everySceneLight();
    if (frame.clusterParams.x >= 1.0)
    {
        float viewZ = max(dot(input.worldPos - frame.cameraPos.xyz, frame.cameraForward.xyz), frame.cameraForward.w);
        lights = froxelLightSet(froxelAt(input.position.xy, viewZ));
    }
    // The mask walked inline, not through LightSet.nextMasked, and the view depth computed under the test above:
    // written otherwise, this program holds more than 128 live VGPRs on AMD's D3D12 compiler, where the scene pass
    // measured 14% slower and more (docs/development/rendering.md).
    float3 Lo = float3(0.0, 0.0, 0.0);
    for (;;)
    {
        while (any(lights.mask != uint2(0u, 0u)))
        {
            int i;
            if (lights.mask.x != 0u)
            {
                i = (int)firstbitlow(lights.mask.x);
                lights.mask.x &= lights.mask.x - 1u;
            }
            else
            {
                i = 32 + (int)firstbitlow(lights.mask.y);
                lights.mask.y &= lights.mask.y - 1u;
            }
            i += (int)lights.base;
            Lo += evaluateDirectLight(
                sceneLight(i),
                i,
                input.worldPos,
                N,
                geoN,
                V,
#ifdef PARADISE_PBR_LAYERED_MATERIAL
                lightF0,
#else
                F0,
#endif
                baseColor.rgb,
                metallic,
                roughness,
                energyComp,
                reflected,
#ifdef PARADISE_PBR_LAYERED_MATERIAL
                f90,
                layers,
                terms,
                coatLight,
#endif
                input.position.xy);
        }
        if (!lights.nextWindow()) break;
    }

    // Ambient: L2 SH sky irradiance per-normal (Godot's sky-SH ambient) when provided; the
    // 3-zone hemisphere blend remains as the fallback, and the flat mode overrides both. With a
    // probe volume on, the probes replace all three for surfaces inside it (their misses already
    // carry the sky), except for a draw whose GI mode is disabled (highlight.z).
    // One pass over the probes answers both the diffuse lookup here and the reflected one below.
    float3 hemisphereColor;
    float3 probeIrradiance;
    float3 probeReflected;
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    float3 R = reflect(-V, layers.isAnisotropic()
        ? anisotropicBentNormal(N, cross(N, terms.anisotropicT), V, roughness, layers.anisotropy) : N);
#else
    float3 R = reflect(-V, N);
#endif
    bool probeLit = false;
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    float3 probeCoat = float3(0.0, 0.0, 0.0);
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // The ambient that lights the back of the surface, for what it lets through: each branch below finds it about the
    // flipped normal as it finds the front's.
    float3 hemisphereBack = float3(0.0, 0.0, 0.0);
    if (probeVolume.origin.w > 0.5 && input.instanceHighlight.z < 0.5
        && sampleProbeIrradianceLayered(input.worldPos, N, R, V, layers, probeIrradiance, probeReflected, probeCoat, hemisphereBack))
#else
    if (probeVolume.origin.w > 0.5 && input.instanceHighlight.z < 0.5
        && sampleProbeIrradianceLayered(input.worldPos, N, R, V, layers, probeIrradiance, probeReflected, probeCoat))
#endif
#else
    if (probeVolume.origin.w > 0.5 && input.instanceHighlight.z < 0.5
        && sampleProbeIrradiancePair(input.worldPos, N, R, V, probeIrradiance, probeReflected))
#endif
    {
        hemisphereColor = probeIrradiance;
        probeLit = true;
    }
    else if (frame.ambientGround.w > 0.5)
    {
        hemisphereColor = frame.ambient.rgb; // flat ambient
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
        hemisphereBack = hemisphereColor;
#endif
    }
    else if (frame.ambientSh[0].w > 0.5)
    {
        // E/π(n) = Σ ĉ_i · Y_i(n): band factors are premultiplied into the coefficients at
        // export; the basis constants (Ramamoorthi & Hanrahan) are applied here.
        float3 n = N;
        float3 sh = frame.ambientSh[0].rgb * 0.282095;
        sh += frame.ambientSh[1].rgb * (0.488603 * n.y);
        sh += frame.ambientSh[2].rgb * (0.488603 * n.z);
        sh += frame.ambientSh[3].rgb * (0.488603 * n.x);
        sh += frame.ambientSh[4].rgb * (1.092548 * n.x * n.y);
        sh += frame.ambientSh[5].rgb * (1.092548 * n.y * n.z);
        sh += frame.ambientSh[6].rgb * (0.315392 * (3.0 * n.z * n.z - 1.0));
        sh += frame.ambientSh[7].rgb * (1.092548 * n.x * n.z);
        sh += frame.ambientSh[8].rgb * (0.546274 * (n.x * n.x - n.y * n.y));
        hemisphereColor = max(sh, 0.0);
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
        // The linear band alone changes sign with the normal.
        float3 linearBand = (frame.ambientSh[1].rgb * n.y + frame.ambientSh[2].rgb * n.z + frame.ambientSh[3].rgb * n.x) * 0.488603;
        hemisphereBack = max(sh - 2.0 * linearBand, 0.0);
#endif
    }
    else
    {
        float3 skyColor = frame.ambient.rgb;
        float3 equatorColor = frame.ambientEquator.rgb;
        float3 groundColor = frame.ambientGround.rgb;
        float hemisphere = dot(N, float3(0.0, 1.0, 0.0)) * 0.5 + 0.5;
        hemisphereColor = hemisphere < 0.5
            ? lerp(groundColor, equatorColor, hemisphere * 2.0)
            : lerp(equatorColor, skyColor, (hemisphere - 0.5) * 2.0);
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
        float below = 1.0 - hemisphere;
        hemisphereBack = below < 0.5
            ? lerp(groundColor, equatorColor, below * 2.0)
            : lerp(equatorColor, skyColor, (below - 0.5) * 2.0);
#endif
    }
    // Screen-space and ray-traced AO also darken only the ambient, like Godot.
    occlusion *= computeSsao(input.position.xy, input.worldPos, N);
    // Sampled, not loaded: the AO target may be a fraction of the frame's size, and bilinear
    // filtering is the upsample.
    if (ssao.rtao.x > 0.5)
        occlusion *= rtAoTexture.SampleLevel(skySpecularSampler, input.position.xy * ssao.screen.xy, 0.0).r;
    // The probes already carry the ambient exposure: their sky term applied it in the trace and
    // their bounce term must not have it. Scaling here again would make the sky share of the
    // indirect light exposure² while the bounce share stays exposure¹.
    float exposure = probeLit ? 1.0 : max(frame.ambient.a, 0.0);

    // Probe irradiance approximates reflected radiance: accurate for rough surfaces, blurred for
    // polished ones. This prevents unlit metals inside rooms; use sky LUTs outside the volume.
#ifndef PARADISE_PBR_LAYERED_MATERIAL
    float f90i = clamp(50.0 * F0.g, metallic, 1.0);
#endif
    // Screen-space reflection first: where it is confident it replaces the environment lookups
    // below, and a rough surface fades it out toward them. A fragment in front of the pre-pass
    // surface (a blended one) is not the surface the ray was traced from, so it takes none.
    float ssrWeight = 0.0;
    float3 ssrColor = float3(0.0, 0.0, 0.0);
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    float ssrConfidence = 0.0;
#endif
    if (ssao.rtao.y > 0.5)
    {
        float2 screenUv = input.position.xy * ssao.screen.xy;
        float4 ssrSample = ssrTexture.SampleLevel(skySpecularSampler, screenUv, 0.0);
        float opaqueDepth = prepassDepthTexture.Load(int3(int2(input.position.xy), 0)).r;
        float onSurface = input.position.z <= opaqueDepth + 1e-4 ? 1.0 : 0.0;
        ssrWeight = ssrSample.a * saturate(1.0 - roughness / max(ssao.rtao.z, 1e-3)) * onSurface;
        ssrColor = ssrSample.rgb;
#ifdef PARADISE_PBR_LAYERED_MATERIAL
        ssrConfidence = ssrSample.a * onSurface;
#endif
    }
    // The ambient's diffuse loses what the environment's reflection below returns in its place (#593): all of
    // `reflected` where the probes or the sky are reflected, the screen-space reflection's weight of it where that
    // stands alone, and nothing where the environment has no reflection to pay for.
    float environmentReflected = reflected * (probeLit || frame.aaSettings.x > 0.5 ? 1.0 : ssrWeight);
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // The two shares of the diffuse light, as evaluateDirectLight has them: the front's reflected, the back's let through.
    float3 ambient = (hemisphereColor * baseColor.rgb * (1.0 - layers.diffuseTransmission)
        + hemisphereBack * layers.diffuseTransmissionColor * layers.diffuseTransmission)
        * (exposure * (1.0 - metallic) * (1.0 - environmentReflected) * occlusion);
#else
    float3 ambient = hemisphereColor * baseColor.rgb
        * (exposure * (1.0 - metallic) * (1.0 - environmentReflected) * occlusion);
#endif
    if (probeLit)
    {
        ambient += probeReflected * energyComp * (F0 * envAb.x + f90i * envAb.y) * occlusion * (1.0 - ssrWeight);
    }
    // Split-sum specular uses gradient LUT rows 0..7 and sun rows 8..15 (stored /4 for HDR
    // headroom). The first directional light supplies the sun; disabling it removes its reflection.
    // AO affects both specular and diffuse ambient.
    else if (frame.aaSettings.x > 0.5)
    {
        float NdotV = clamp(dot(N, V), 0.0001, 1.0);
        float vHalf = (clamp(roughness, 0.0, 1.0) * 7.0 + 0.5) / 16.0;
        // SampleLevel, not Sample: this branch now sits under a per-fragment condition (whether
        // the probes answered), and WGSL forbids an implicit-derivative sample in non-uniform
        // control flow — the module fails to compile and Dawn drops the whole frame. The LUT has
        // one mip, so the explicit level costs nothing.
        float3 prefiltered = skySpecularLut.SampleLevel(skySpecularSampler, float2(R.y * 0.5 + 0.5, vHalf), 0.0).rgb;
        // The sun is the scene's first directional light, dark or not.
        if (frame.lightSets.sun != 0xffffffffu)
        {
            float cosToSun = dot(R, normalize(sceneLight((int)frame.lightSets.sun).directionAndRange.xyz));
            prefiltered += skySpecularLut.SampleLevel(skySpecularSampler,
                float2(cosToSun * 0.5 + 0.5, 0.5 + vHalf), 0.0).rgb * 4.0;
        }
        // Godot's indirect-specular combine (scene_forward_clustered.glsl): the split-sum pair
        // with the cheap-luminance f90 and the multiscatter energy compensation (envAb/energyComp
        // computed once per fragment above).
        ambient += prefiltered * energyComp * (F0 * envAb.x + f90i * envAb.y) * occlusion * (1.0 - ssrWeight);
    }
    ambient += ssrColor * ssrWeight * energyComp * (F0 * envAb.x + f90i * envAb.y) * occlusion;
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    // The sheen's lobe is as wide as the diffuse one, so it takes the irradiance, not a reflection. Its
    // albedo is both what it adds and what the layers under it lost: the sum gains no energy.
    if (layers.hasSheen())
        ambient = ambient * terms.sheenScale + layers.sheenColor * hemisphereColor
            * (sheenAlbedo(saturate(dot(N, V)), layers.sheenRoughness) * exposure * occlusion);
#endif

    float3 color = ambient + Lo;
#if !defined(PARADISE_PBR_EXTENDED_MATERIAL) || !defined(PARADISE_PBR_LAYERED_MATERIAL)
    float transmission = saturate(materialUniforms().transmissionFactor);
#endif
    if (transmission > 0.0)
    {
        float fresnel = glassFresnel(N, V);
        color = lerp(color, applyGlassResponse(color, baseColor.rgb, fresnel), transmission);
        baseColor.a = saturate(baseColor.a * lerp(1.0, 0.12, transmission) + fresnel * 0.05);
    }

    // Emissive (texture/procedural for the stock path, anything for extensions) — HDR, blooms
    // in composite.
    color += emissive;

#ifdef PARADISE_PBR_LAYERED_MATERIAL
    // The coat lies over all of it, emission included: what it reflects does not get through.
    if (layers.clearcoat > 0.0)
    {
        coatLight += coatEnvironment(layers, V, probeLit, probeCoat, float4(ssrColor, ssrConfidence)) * occlusion;
        color = lerp(color, coatLight, clearcoatWeight(layers.clearcoat, dot(layers.clearcoatNormal, V)));
    }
#endif

    // Highlight flash (selection/hit feedback): additive push toward white.
    color += input.instanceHighlight.x * 0.35;

    // Leave tone mapping to composite.slang so HDR lighting and emissive also feed bloom.
    return float4(color, baseColor.a);
}

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
// The transmission texture where the stock surface read the material's others (resolveExtendedSurface), 1 without one:
// PbrSurface has no field for it.
static float resolvedTransmission;

/// KHR_materials_transmission's factor times its texture.
float materialTransmission()
{
    return saturate(materialUniforms().transmissionFactor * resolvedTransmission);
}
#endif

#ifdef PARADISE_PBR_LAYERED_MATERIAL
/// The lighting path of a surface with layers of its own; see shadePbrCoreMasked for `covered`.
float4 shadeLayered(FragmentInput input, float3 N, float4 baseColor, float metallic, float roughness,
                    float occlusion, float3 emissive, PbrLayers layers)
{
    preparePbrSurface(input, N, baseColor, metallic, roughness, emissive);
    preparePbrLayers(layers);
    return lightPbrSurface(input, N, baseColor, metallic, roughness, occlusion, emissive, layers
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
        , materialTransmission()
#endif
        );
}

float4 shadeLayeredMasked(FragmentInput input, float3 N, float4 baseColor, float metallic, float roughness,
                          float occlusion, float3 emissive, PbrLayers layers, bool covered)
{
    preparePbrSurface(input, N, baseColor, metallic, roughness, emissive);
    preparePbrLayers(layers);
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    float transmission = materialTransmission();
#endif
    if (!covered)
    {
        discard;
        return float4(0.0, 0.0, 0.0, 0.0);
    }
    return lightPbrSurface(input, N, baseColor, metallic, roughness, occlusion, emissive, layers
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
        , transmission
#endif
        );
}
#endif

/// The fragment seam: the WHOLE lighting path given a resolved surface. The caller owns the
/// shading normal (already normal-mapped, gradient-derived, whatever) and the material sample:
///   N         — world-space shading normal (unit)
///   baseColor — rgba albedo (a = coverage for blend materials)
///   metallic / roughness — the metallic-roughness pair (roughness re-clamped here)
///   occlusion — baked/texture occlusion, 1 for none (SSAO is applied on top, inside)
///   emissive  — HDR emissive added after lighting (blooms in composite)
/// Returns LINEAR HDR + alpha, same contract as the built-in entry points. In a program compiled with
/// PARADISE_PBR_LAYERED_MATERIAL the extensions' layers are those of the material's factors.
float4 shadePbrCore(FragmentInput input, float3 N, float4 baseColor,
                    float metallic, float roughness, float occlusion, float3 emissive)
{
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    return shadeLayered(input, N, baseColor, metallic, roughness, occlusion, emissive, materialLayers(input));
#else
    preparePbrSurface(input, N, baseColor, metallic, roughness, emissive);
    return lightPbrSurface(input, N, baseColor, metallic, roughness, occlusion, emissive);
#endif
}

/// shadePbrCore for a surface a mask may cut out: a fragment that is not `covered` is discarded
/// and lit by nothing.
/// A `discard` ahead of shadePbrCore draws the same image, but pays for the whole lighting path on
/// every fragment it cuts out: WGSL keeps a discarded fragment running, so that the derivatives
/// its neighbours take stay defined, and Dawn's backends follow it. Here the fragment returns as
/// soon as those derivatives are taken, which for a leaf card is most of its quad.
float4 shadePbrCoreMasked(FragmentInput input, float3 N, float4 baseColor,
                          float metallic, float roughness, float occlusion, float3 emissive, bool covered)
{
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    return shadeLayeredMasked(input, N, baseColor, metallic, roughness, occlusion, emissive, materialLayers(input), covered);
#else
    preparePbrSurface(input, N, baseColor, metallic, roughness, emissive);
    if (!covered)
    {
        discard;
        return float4(0.0, 0.0, 0.0, 0.0);
    }
    return lightPbrSurface(input, N, baseColor, metallic, roughness, occlusion, emissive);
#endif
}

#endif // PARADISE_PBR_SHADING_SLANG
