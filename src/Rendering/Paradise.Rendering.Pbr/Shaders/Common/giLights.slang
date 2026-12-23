#ifndef PARADISE_GI_LIGHTS
#define PARADISE_GI_LIGHTS

// Matches GiLightHierarchy: the lights the probes bounce, as nodes in preorder. First a leaf for each
// light that reaches everywhere (directional ones and local ones with no range cutoff), whose box holds
// every point; then a BVH of the finite-range lights.
//
// The nodes lie in a storage buffer the program already binds, as probeTrace has none left of the eight a
// stage may: include this after defining int2 giLightWord(uint index), which reads that buffer. Not in a
// uniform block: the D3D12 compiler (FXC) does not finish on one long enough for 1,024 lights.
struct GiLightTree
{
    uint nodeCount;
    uint firstWord; // giLightWord's index of node 0
};

[[vk::binding(1, 0)]]
ConstantBuffer<GiLightTree> giLightTree;

// A node is four int2 words (GiLightNode): its box's minimum and the node to go on from when the box does
// not hold the point, then its maximum and a leaf's scene light slot, or NoGiLight.
static const uint GiLightNodeWords = 4;
static const uint NoGiLight = 0xffffffffu;

/// Finds the next light whose box holds a point, from node `index` on (0 to start), and moves `index` past it;
/// false once there is none. The lights come in the tree's order, not by slot.
bool nextGiLight(float3 position, inout uint index, out uint slot)
{
    slot = NoGiLight;
    while (index < giLightTree.nodeCount)
    {
        uint word = giLightTree.firstWord + index * GiLightNodeWords;
        int2 minXY = giLightWord(word);
        int2 minZEscape = giLightWord(word + 1);
        int2 maxXY = giLightWord(word + 2);
        int2 maxZLight = giLightWord(word + 3);
        float3 minBounds = float3(asfloat(minXY), asfloat(minZEscape.x));
        float3 maxBounds = float3(asfloat(maxXY), asfloat(maxZLight.x));
        if (any(position < minBounds) || any(position > maxBounds))
        {
            index = asuint(minZEscape.y);
            continue;
        }
        index++;
        slot = asuint(maxZLight.y);
        if (slot != NoGiLight) return true;
    }
    return false;
}

#endif
