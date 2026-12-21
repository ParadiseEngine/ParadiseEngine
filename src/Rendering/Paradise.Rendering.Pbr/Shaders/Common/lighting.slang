// Shared raster and probe-tracer lighting: frame uniforms, lights, attenuation and shadow lookup.
// Only group-1 bindings 0..2 and 9 belong here; Slang retains included globals, so raster-only
// bindings stay in uniforms.slang.
#ifndef PARADISE_LIGHTING_SLANG
#define PARADISE_LIGHTING_SLANG

static const float PI = 3.14159265359;
// The froxel masks' width (two words a froxel, lightMasks) and the CPU tables' size: no buffer
// layout depends on it. Mirrored by FrameUniformsGpu.MaxSceneLights.
static const int MaxSceneLights = 64;

// Shadow views a frame may plan, independent of the light count and the physical atlas extent.
// Mirrored by FrameUniformsGpu.MaxShadowViews.
static const int MaxShadowViews = 384;

struct SceneLight
{
    float4 positionAndType;       // xyz: position, w: 0 directional / 1 point / 2 spot
    float4 directionAndRange;     // xyz: direction from surface to light, w: range
    float4 colorAndIntensity;     // rgb: color, w: intensity
    float4 spotAngles;            // x: outer angle degrees, y: inner angle degrees, z: base shadow-view index (<0 = no shadow), w: shadow strength (0 = none)
    float4 shadowAtlas;           // x: distance-attenuation decay, y: view count (1..4 dir, 1 spot, 6 point), z: LIGHT_PARAM_SPECULAR, w: soft-shadow flag
    float4 sizeParams;            // x: LIGHT_PARAM_SIZE (directional: precomputed 1−cos(angular); point/spot: world radius), y: shadow texel world size (directional: metres; point/spot: metres per metre of receiver distance), z: indirect energy (how much of the light the probes bounce), w: PCSS world radius or tan(angular radius)
};

struct FrameUniforms
{
    float4   cameraPos;      // World-space camera position (xyz), w unused
    float4   ambient;        // Ambient sky color (rgb) + exposure multiplier (a)
    float4   ambientEquator; // Ambient equator color (rgb), w: scene light count
    float4   ambientGround;  // Ambient ground color (rgb), w: flat ambient flag
    float4   aaSettings;     // x: sky specular enabled, y: specularAA variance, z: specularAA clamp, w: unused
    // L2 spherical-harmonic sky irradiance (E/π), 9 RGB coefficients in Ramamoorthi order
    // (Y00, Y1-1, Y10, Y11, Y2-2, Y2-1, Y20, Y21, Y22) with the band factors Â=(1, 2/3, 1/4)
    // premultiplied at export — the per-normal ambient Godot's sky-SH produces, replacing the
    // 3-zone hemisphere blend. ambientSh[0].w > 0.5 enables the SH path (zones are the fallback).
    float4   ambientSh[9];
    // Forward+ clustering (Godot's froxel model, binned in compute by lightCull.slang): the screen
    // is tiled 32x32 px and view depth is split into logarithmic slices; clusterMasks holds TWO
    // uint bitmask words per froxel (word i>>5, bit i&31 = sceneLight(i) overlaps it).
    // Directional lights are never clustered.
    float4   cameraForward;  // xyz: world-space camera forward (unit), w: cluster near
    float4   clusterParams;  // x: tilesX, y: tilesY, z: zSlices, w: cluster far (x<1 disables)
    float4   shadowSettings; // x: 1/atlasSize, y: tonemap mode, z: exposure, w: white
    float4   time;           // x: elapsed seconds (procedural material animation), y: TAA sample (0 without TAA), zw unused
    float4   shadowFilter;   // x: maximum PCSS radius in texels, y: cascade blend fraction, z: frameLights element of shadow view 0
    // Inverse of the camera view-projection: how a screen-space effect turns a pre-pass depth
    // back into a world position, instead of storing positions at 32-bit float per pixel.
    float4x4 invViewProj;
    float4x4 viewProj;
    float4 contactShadowSettings; // x length, y thickness, z steps, w strength (zero disables)
    // Slot bitmasks, word i>>5 and bit i&31 for sceneLight(i): xy the lights no froxel mask
    // holds (directional), zw every live slot (i < scene light count).
    uint4 lightMasks;
};

[[vk::binding(0, 1)]]
ConstantBuffer<FrameUniforms> frame;

// The frame's lights, then its shadow views, in one storage buffer: the probe trace already binds
// seven others, and WebGPU's default is eight a stage. Scene light slot i is element i, and shadow
// view v is element frame.shadowFilter.z + v, just past the lights. An element is seven words, as
// many as a view needs; a light uses six (SceneLight) and leaves the seventh unused. A view's words
// are its world-to-clip matrix row by row as the CPU's row-vector convention writes it, then its
// rect, data and depth (shadowViewRect, shadowViewData, shadowViewDepth below).
struct FrameLight
{
    float4 words[7];
};

[[vk::binding(9, 1)]]
StructuredBuffer<FrameLight> frameLights;

/// Scene light slot i, for i below the scene light count (frame.ambientEquator.w).
SceneLight sceneLight(int i)
{
    SceneLight light;
    light.positionAndType = frameLights[i].words[0];
    light.directionAndRange = frameLights[i].words[1];
    light.colorAndIntensity = frameLights[i].words[2];
    light.spotAngles = frameLights[i].words[3];
    light.shadowAtlas = frameLights[i].words[4];
    light.sizeParams = frameLights[i].words[5];
    return light;
}

/// Shadow view v's element of frameLights; a light's views are v = light.spotAngles.z + face.
int shadowViewElement(int view)
{
    return int(frame.shadowFilter.z) + view;
}

/// Shadow view v's clip-space position of a world-space point.
float4 shadowViewClip(int view, float3 position)
{
    int e = shadowViewElement(view);
    float4x4 rows = float4x4(frameLights[e].words[0], frameLights[e].words[1], frameLights[e].words[2], frameLights[e].words[3]);
    return mul(float4(position, 1), rows);
}

/// xy offset, zw extent of shadow view v's inset viewport in the atlas.
float4 shadowViewRect(int view) { return frameLights[shadowViewElement(view)].words[4]; }

/// x world texel, yz camera split near/far, w physical array layer.
float4 shadowViewData(int view) { return frameLights[shadowViewElement(view)].words[5]; }

/// xy light near/far, z perspective flag, w viewport resolution.
float4 shadowViewDepth(int view) { return frameLights[shadowViewElement(view)].words[6]; }

// Shader API 2 shims (SHADER_API.md): the frame arrays #547 moved into frameLights, kept as
// properties of FrameUniforms that read through the accessors above, so a game shader that still
// names them compiles with a warning that names the replacement. They hold no data, so the
// uniform block's layout is unchanged. Shader API 3 removes them.
struct DeprecatedSceneLights
{
    __subscript(int i) -> SceneLight { get { return sceneLight(i); } }
}

struct DeprecatedShadowViewMatrices
{
    // The old uniform held the CPU's row-vector matrix read column-major, for mul(matrix, vector).
    __subscript(int view) -> float4x4
    {
        get
        {
            int e = shadowViewElement(view);
            return transpose(float4x4(frameLights[e].words[0], frameLights[e].words[1], frameLights[e].words[2], frameLights[e].words[3]));
        }
    }
}

struct DeprecatedShadowViewRects
{
    __subscript(int view) -> float4 { get { return shadowViewRect(view); } }
}

struct DeprecatedShadowViewData
{
    __subscript(int view) -> float4 { get { return shadowViewData(view); } }
}

struct DeprecatedShadowViewDepth
{
    __subscript(int view) -> float4 { get { return shadowViewDepth(view); } }
}

extension FrameUniforms
{
    [deprecated("shader API 2: frame.sceneLights[i] is sceneLight(i)")]
    property DeprecatedSceneLights sceneLights { get { DeprecatedSceneLights shim; return shim; } }

    [deprecated("shader API 2: mul(frame.sceneLightShadowMatrices[v], float4(p, 1)) is shadowViewClip(v, p)")]
    property DeprecatedShadowViewMatrices sceneLightShadowMatrices { get { DeprecatedShadowViewMatrices shim; return shim; } }

    [deprecated("shader API 2: frame.shadowViewRects[v] is shadowViewRect(v)")]
    property DeprecatedShadowViewRects shadowViewRects { get { DeprecatedShadowViewRects shim; return shim; } }

    [deprecated("shader API 2: frame.shadowViewData[v] is shadowViewData(v)")]
    property DeprecatedShadowViewData shadowViewData { get { DeprecatedShadowViewData shim; return shim; } }

    [deprecated("shader API 2: frame.shadowViewDepth[v] is shadowViewDepth(v)")]
    property DeprecatedShadowViewDepth shadowViewDepth { get { DeprecatedShadowViewDepth shim; return shim; } }
}

// Shadow atlas (a single Depth32Float 2D array with one physical layer) + comparison
// sampler occupy group-1 bindings 1 and 2. The generated WGSL
// declares shadowTexture as texture_2d_array<f32>; a build-time patch (Slang.targets) rewrites it
// to texture_depth_2d_array, which WGSL requires for textureSampleCompareLevel (Slang issue #6942).
// The loader forces the matching bind-group layout (DepthTextureArray + ComparisonSampler) by these
// exact names.
[[vk::binding(1, 1)]]
Texture2DArray<float> shadowTexture;

[[vk::binding(2, 1)]]
SamplerComparisonState shadowSampler;


float getDistanceAttenuation(float distanceToLight, float range, float decay)
{
    if (range <= 0.0)
    {
        return 1.0;
    }

    // Godot's get_omni_attenuation: window² · pow(distance, -decay) with a (d/range)^4 cutoff. The
    // 4th-power window keeps the light near full strength before cutting sharply at the range boundary.
    // decay is the exported LIGHT_PARAM_ATTENUATION (Godot's default 1.0 is inverse-LINEAR, not
    // inverse-square) — matching it is what makes the light pool the right size/brightness.
    float nd = distanceToLight / range;
    nd *= nd;              // (d/range)^2
    nd *= nd;              // (d/range)^4
    float window = saturate(1.0 - nd);
    float smoothRangeFade = window * window;
    float dist = max(distanceToLight, 0.0001);
    return smoothRangeFade * pow(dist, -decay);
}

float getSpotAttenuation(SceneLight light, float3 surfaceToLight)
{
    // Match Godot's linear spot-angle attenuation: full on-axis, zero at the outer cone. The
    // inner-angle field is unused; using equal inner/outer angles creates a hard disc.
    float3 lightToSurface = -surfaceToLight;
    float3 coneDirection = -normalize(light.directionAndRange.xyz);
    float cosTheta = dot(lightToSurface, coneDirection);
    float coneCos = cos(radians(light.spotAngles.x * 0.5)); // cosine of the cone half-angle
    float scos = max(cosTheta, coneCos);
    float denom = max(1.0 - coneCos, 1e-4); // guards a degenerate 0°-outer-angle spot (coneCos == 1)
    float spotRim = max(1e-4, (1.0 - scos) / denom);
    return 1.0 - spotRim; // 1 - pow(spotRim, spot_angle_attenuation); default exponent 1
}

// Shadow bias scales with actual texel size: directional uses meters; point/spot use meters per
// receiver-distance meter.
// Normal offset covers center-texel quantization, with a grazing-angle cap to limit contact light
// leaks. Receiver-plane bias adjusts each PCF tap to its own projected depth, keeping normal offset
// small even for wide filters. ShadowDepthBias adds a small residual NDC offset.
static const float ShadowDepthBias = 0.0004;
// Lift is ShadowNormalBiasTexels*(1+tan(angle)), capped at grazing angles. Larger offsets widen
// contact light leaks; capped residual acne occurs where direct light is weak.
static const float ShadowNormalBiasTexels = 0.5;      // soft path: plane bias covers the disk
static const float ShadowNormalBiasTexelsHard = 1.0;  // hard path: no plane bias, hw 2x2 footprint
static const float ShadowMaxSlopeTexels = 2.0;    // cap on the total lift, in texels
// Cap receiver-plane NDC adjustment to limit leaks at caster silhouettes. A larger legacy-fit depth
// range makes the same cap looser where texels are also coarser.
static const float ShadowPlaneBiasClamp = 0.01;

// Cube face index (point lights) from the dominant axis of the light→surface direction.
int getPointShadowFace(float3 dir)
{
    float3 a = abs(dir);
    if (a.x >= a.y && a.x >= a.z) return dir.x > 0.0 ? 0 : 1;
    if (a.y >= a.z)               return dir.y > 0.0 ? 2 : 3;
    return dir.z > 0.0 ? 4 : 5;
}

// Interleaved Gradient Noise (Godot's quick_hash) — decorrelates the per-pixel PCF disk rotation.
float shadowDiskHash(float2 pos)
{
    const float3 magic = float3(0.06711056, 0.00583715, 52.9829189);
    return frac(magic.z * frac(dot(pos, magic.xy)));
}

// geoN is the GEOMETRIC normal (front-face-corrected interpolated vertex normal), not the
// normal-mapped shading normal: every quantity here — the lift direction, the slope factor, the
// receiver-plane basis — describes the real surface the shadow map rasterized. A normal-mapped
// floor's shading normal tilts the solved plane away from the actual geometry, turning the
// per-tap depth adjustment into a per-texel error in either direction; the shading normal stays
// the lighting's business only. (It also keeps the degenerate-tangent NaN path of sampleNormal
// out of the shadow lookup entirely.)
// A rotated Poisson disk is shared by blocker search and the variable-radius PCF filter.
static const float2 ShadowPoisson[16] = {
    float2(-0.94201624,-0.39906216), float2(0.94558609,-0.76890725),
    float2(-0.09418410,-0.92938870), float2(0.34495938,0.29387760),
    float2(-0.91588581,0.45771432), float2(-0.81544232,-0.87912464),
    float2(-0.38277543,0.27676845), float2(0.97484398,0.75648379),
    float2(0.44323325,-0.97511554), float2(0.53742981,-0.47373420),
    float2(-0.26496911,-0.41893023), float2(0.79197514,0.19090188),
    float2(-0.24188840,0.99706507), float2(-0.81409955,0.91437590),
    float2(0.19984126,0.78641367), float2(0.14383161,-0.14100790)
};

float shadowLinearDepth(float depth, float4 projection)
{
    return projection.z > 0.5
        ? projection.x * projection.y / max(projection.y - depth * (projection.y - projection.x), 1e-6)
        : lerp(projection.x, projection.y, depth);
}

/// What every tap of one soft-shadow lookup shares: the receiver in the atlas, its depth-gradient
/// bias and the disk's rotation for this pixel.
struct PcssTaps
{
    float2 uv;
    float2 uvMin;
    float2 uvMax;
    float texel;
    float2 gradient;
    float compare;
    float layer;
    float4 projection;
    float cr;
    float sr;
};

float2 pcssTapUv(PcssTaps t, int k, float radius)
{
    float2 offset = float2(t.cr * ShadowPoisson[k].x + t.sr * ShadowPoisson[k].y,
                          -t.sr * ShadowPoisson[k].x + t.cr * ShadowPoisson[k].y);
    return clamp(t.uv + offset * (t.texel * radius), t.uvMin, t.uvMax);
}

void pcssBlockerTap(PcssTaps t, int k, float radius, inout float blockers, inout float blockerSum)
{
    float2 tap = pcssTapUv(t, k, radius);
    float dz = clamp(dot(t.gradient, tap - t.uv), -ShadowPlaneBiasClamp, ShadowPlaneBiasClamp);
    float depth = shadowTexture.Load(int4(int2(tap / t.texel), int(t.layer), 0));
    if (depth < t.compare + dz)
    {
        blockerSum += shadowLinearDepth(depth - dz, t.projection);
        blockers += 1;
    }
}

float pcssFilterTap(PcssTaps t, int k, float radius)
{
    float2 tap = pcssTapUv(t, k, radius);
    float dz = clamp(dot(t.gradient, tap - t.uv), -ShadowPlaneBiasClamp, ShadowPlaneBiasClamp);
    return shadowTexture.SampleCmpLevelZero(shadowSampler, float3(tap, t.layer), t.compare + dz);
}

float sampleShadowView(SceneLight light, int index, float3 worldPos, float3 geoN,
                       float3 surfaceToLight, float2 fragCoord)
{
    float4 rect = shadowViewRect(index);
    float4 data = shadowViewData(index);
    float4 projection = shadowViewDepth(index);
    float texelWorld = data.x;
    if (light.positionAndType.w > 0.5) texelWorld *= length(light.positionAndType.xyz - worldPos);
    float ndotl = saturate(dot(geoN, surfaceToLight));
    float slope = sqrt(saturate(1.0 - ndotl * ndotl)) / max(ndotl, 0.05);
    float biasTexels = light.shadowAtlas.w > 0.5 ? ShadowNormalBiasTexels : ShadowNormalBiasTexelsHard;
    float3 samplePos = worldPos + geoN * (texelWorld * min(biasTexels * (1.0 + slope), ShadowMaxSlopeTexels));
    float4 shadowPos = shadowViewClip(index, samplePos);
    if (shadowPos.w <= 0) return 1;
    float3 ndc = shadowPos.xyz / shadowPos.w;
    float2 localUv = ndc.xy * float2(0.5, -0.5) + 0.5;
    if (any(localUv < 0) || any(localUv > 1) || ndc.z < 0 || ndc.z > 1) return 1;
    float2 uv = rect.xy + localUv * rect.zw;
    float texel = frame.shadowSettings.x;
    // Clamp to TEXEL CENTERS in this viewport. Hardware 2x2 PCF cannot read another tile.
    float2 uvMin = rect.xy + texel * 0.5;
    float2 uvMax = rect.xy + rect.zw - texel * 0.5;
    float compare = ndc.z - ShadowDepthBias;
    if (light.shadowAtlas.w <= 0.5)
        return shadowTexture.SampleCmpLevelZero(shadowSampler, float3(clamp(uv, uvMin, uvMax), data.w), compare);

    float3 t1 = normalize(cross(geoN, abs(geoN.y) < 0.9 ? float3(0,1,0) : float3(1,0,0)));
    float3 t2 = cross(geoN, t1);
    float step = max(texelWorld, 1e-4);
    float4 q1 = shadowViewClip(index, samplePos + t1 * step);
    float4 q2 = shadowViewClip(index, samplePos + t2 * step);
    float3 e1 = q1.xyz / max(q1.w, 1e-6) - ndc;
    float3 e2 = q2.xyz / max(q2.w, 1e-6) - ndc;
    float det = e1.x * e2.y - e1.y * e2.x;
    float2 gradient = abs(det) > 1e-9
        ? float2(e1.z * e2.y - e1.y * e2.z, e1.x * e2.z - e1.z * e2.x) / det
        : float2(0,0);
    // Convert from light NDC to ATLAS UV, preserving receiver-plane bias after packing.
    gradient *= float2(2,-2) / rect.zw;
    float angle = shadowDiskHash(fragCoord) * 2 * PI;
    PcssTaps taps;
    taps.uv = uv;
    taps.uvMin = uvMin;
    taps.uvMax = uvMax;
    taps.texel = texel;
    taps.gradient = gradient;
    taps.compare = compare;
    taps.layer = data.w;
    taps.projection = projection;
    taps.cr = cos(angle);
    taps.sr = sin(angle);
    // Each tap rotates its disk point where it is read: a 16-entry offset array kept across both
    // loops measured slower on D3D12 (Dozen, RDNA 2). A run-time tap count measured slower still.
    float blockers = 0, blockerSum = 0;
    float maxRadius = frame.shadowFilter.x;
    [unroll] for (int k = 0; k < 16; k++) pcssBlockerTap(taps, k, maxRadius, blockers, blockerSum);
    if (blockers == 0) return 1;
    float receiver = shadowLinearDepth(compare, projection);
    float blocker = blockerSum / blockers;
    float separation = max(0, receiver - blocker);
    float penumbraWorld = separation * light.sizeParams.w;
    if (projection.z > 0.5) penumbraWorld /= max(blocker, 1e-4);
    float radius = clamp(penumbraWorld / max(texelWorld, 1e-6), 0.5, maxRadius);
    float lit = 0;
    [unroll] for (int k = 0; k < 16; k++) lit += pcssFilterTap(taps, k, radius);
    return lit / 16;
}

// lightIndex is retained for custom-shader source compatibility; spotAngles.z supplies the view index.
float sampleSceneLightShadow(SceneLight light, int lightIndex, float3 worldPos, float3 geoN, float3 surfaceToLight, float2 fragCoord)
{
    if (light.spotAngles.w <= 0 || light.shadowAtlas.y <= 0 || light.spotAngles.z < 0) return 1;
    int first = int(light.spotAngles.z), count = int(light.shadowAtlas.y), face = 0;
    float cameraDepth = dot(worldPos - frame.cameraPos.xyz, frame.cameraForward.xyz);
    if (light.positionAndType.w < 0.5)
    {
        if (cameraDepth > shadowViewData(first + count - 1).z) return 1;
        [unroll] for (int c = 0; c < 3; c++)
            if (c < count - 1 && cameraDepth > shadowViewData(first + c).z) face = c + 1;
    }
    else if (light.positionAndType.w > 0.5 && light.positionAndType.w < 1.5)
    {
        // Choose the cube face from the biased receiver, keeping cube seams consistent with
        // the projection performed by sampleShadowView.
        float texelWorld = shadowViewData(first).x * length(light.positionAndType.xyz - worldPos);
        float ndotl = saturate(dot(geoN, surfaceToLight));
        float slope = sqrt(saturate(1 - ndotl * ndotl)) / max(ndotl, 0.05);
        float bias = light.shadowAtlas.w > 0.5 ? ShadowNormalBiasTexels : ShadowNormalBiasTexelsHard;
        face = getPointShadowFace(worldPos + geoN * (texelWorld * min(bias * (1 + slope), ShadowMaxSlopeTexels)) - light.positionAndType.xyz);
    }
    float lit = sampleShadowView(light, first + face, worldPos, geoN, surfaceToLight, fragCoord);
    if (light.positionAndType.w < 0.5)
    {
        float4 split = shadowViewData(first + face);
        float blend = saturate((cameraDepth - (split.z - (split.z - split.y) * frame.shadowFilter.y)) /
                              max((split.z - split.y) * frame.shadowFilter.y, 1e-5));
        if (blend > 0)
        {
            float next = face + 1 < count ? sampleShadowView(light, first + face + 1, worldPos, geoN, surfaceToLight, fragCoord) : 1;
            lit = lerp(lit, next, blend);
        }
    }
    return lerp(1 - light.spotAngles.w, 1, lit);
}

#endif // PARADISE_LIGHTING_SLANG
