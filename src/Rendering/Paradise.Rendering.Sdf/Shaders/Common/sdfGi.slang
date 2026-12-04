// Binding-free layout of the SDF path's irradiance probes, shared by the passes that trace,
// blend and sample them. SdfGiUniformsGpu mirrors the struct and SdfGiMath.cs the ray set.
#ifndef PARADISE_SDF_GI_SLANG
#define PARADISE_SDF_GI_SLANG

// Texels a probe owns in its atlas row: mean radiance, its first moment along x, y and z, validity.
static const int SDF_PROBE_TEXELS = 5;

// The probes' distance atlas, which weighs a probe by whether it sees the point it lights
// (Majercik et al. 2019): each probe owns a tile of SDF_PROBE_DISTANCE_TEXELS squared texels, a
// direction each through sdfOctEncode, holding in r the mean distance to the nearest surface along
// it and in g the mean of its square, both in probe spacings. A border of one texel, copied from
// across the tile's edges, keeps a bilinear read inside the tile. SdfGiMath.DistanceTexels is the
// CPU twin.
static const int SDF_PROBE_DISTANCE_TEXELS = 14;
static const int SDF_PROBE_DISTANCE_TILE = SDF_PROBE_DISTANCE_TEXELS + 2;
// Stored distances are capped at this many probe spacings, farther than any lookup asks about:
// a lookup's point lies within the cell of its eight probes, or at most a cell outside the grid.
// SdfGiMath.DistanceReach.
static const float SDF_PROBE_DISTANCE_REACH = 3.5;
// How sharply a distance texel prefers the rays nearest its direction: cos^50, as DDGI has it.
static const float SDF_PROBE_DISTANCE_SHARPNESS = 50.0;

struct SdfGiUniforms
{
    float4 origin;        // xyz world position of probe (0, 0, 0), w spacing
    float4 counts;        // xyz probes along each axis, w probes per atlas row
    float4 params;        // x intensity (0 = no probes), y 1 = weigh probes by their stored distances, z normal bias, w rays per probe
    float4 update;        // x blend weight of this frame's rays, y longest ray, z clearance at which a probe is fully valid, w bounce gain
    float4x4 rayRotation; // this frame's rotation of the ray set
};

// One direction of a spherical Fibonacci set, an even cover of the sphere, turned by the frame's
// rotation so successive frames sample between each other's rays.
float3 sdfGiRayDirection(int ray, int count, float4x4 rotation)
{
    float z = 1.0 - (2.0 * (float)ray + 1.0) / (float)count;
    float radius = sqrt(max(1.0 - z * z, 0.0));
    float phi = 2.39996323 * (float)ray; // the golden angle
    return normalize(mul(rotation, float4(radius * cos(phi), radius * sin(phi), z, 0.0)).xyz);
}

int2 sdfProbeTexel(int probe, int coefficient, int perRow)
{
    return int2(SDF_PROBE_TEXELS * (probe % perRow) + coefficient, probe / perRow);
}

// The first texel, border included, of a probe's tile in the distance atlas, which lays tiles
// out as the light atlas lays out probes: perRow to a row.
int2 sdfProbeDistanceTile(int probe, int perRow)
{
    return SDF_PROBE_DISTANCE_TILE * int2(probe % perRow, probe / perRow);
}

// The interior texel a tile's texel t holds: itself inside, and for the border the texel across
// the edge it lies on. An octahedral map meets itself mirrored along each edge, and its four
// corners are one direction, so a border corner holds the interior corner diagonally opposite.
// SdfGiMath.DistanceBorderSource is the CPU twin.
int2 sdfProbeDistanceSource(int2 t)
{
    int n = SDF_PROBE_DISTANCE_TEXELS;
    bool left = t.x == 0;
    bool right = t.x == n + 1;
    bool top = t.y == 0;
    bool bottom = t.y == n + 1;
    if ((left || right) && (top || bottom)) return int2(left ? n : 1, top ? n : 1);
    if (left || right) return int2(left ? 1 : n, n + 1 - t.y);
    if (top || bottom) return int2(n + 1 - t.x, top ? 1 : n);
    return t;
}

// A unit vector as a point of the octahedron |x| + |y| + |z| = 1 unfolded onto [-1, 1]^2, the
// lower half folded over the corners: two channels of a target hold a normal, and a probe's
// distance tile a direction a texel. Up maps to the origin, where half floats are finest, so level
// ground keeps its normal exactly. SdfGiMath.OctEncode and OctDecode are the CPU twins.
float2 sdfOctEncode(float3 n)
{
    n /= abs(n.x) + abs(n.y) + abs(n.z);
    float2 e = n.xz;
    if (n.y < 0.0)
        e = (1.0 - abs(e.yx)) * float2(e.x >= 0.0 ? 1.0 : -1.0, e.y >= 0.0 ? 1.0 : -1.0);
    return e;
}

float3 sdfOctDecode(float2 e)
{
    float3 n = float3(e.x, 1.0 - abs(e.x) - abs(e.y), e.y);
    float fold = saturate(-n.y);
    n.x += n.x >= 0.0 ? -fold : fold;
    n.z += n.z >= 0.0 ? -fold : fold;
    return normalize(n);
}

#endif // PARADISE_SDF_GI_SLANG
