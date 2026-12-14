// Clears one shadow-atlas tile to the far depth inside a pass that loads the atlas: a triangle over
// the whole viewport, drawn with CompareFunction.Always. The viewport's depth range is [1, 1], so
// every fragment stores exactly the 1.0 a LoadOp.Clear would, wherever z lies inside the clip volume.

struct ClearOutput
{
    float4 position : SV_Position;
};

[shader("vertex")]
ClearOutput vertexMain(uint vertexId : SV_VertexID)
{
    ClearOutput output;
    float2 corner = float2((vertexId << 1) & 2, vertexId & 2);
    output.position = float4(corner * 2.0 - 1.0, 0.5, 1.0);
    return output;
}
