// A mesh shader that emits one green triangle covering the target's left half, from no vertex input at all.

struct MeshVertex
{
    float4 pos : SV_Position;
    float4 color : COLOR;
};

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(1, 1, 1)]
void meshMain(out vertices MeshVertex verts[3], out indices uint3 tris[1])
{
    SetMeshOutputCounts(3, 1);
    verts[0].pos = float4(-1.0, -1.0, 0.5, 1.0);
    verts[1].pos = float4(0.0, -1.0, 0.5, 1.0);
    verts[2].pos = float4(-1.0, 3.0, 0.5, 1.0);
    verts[0].color = float4(0.0, 1.0, 0.0, 1.0);
    verts[1].color = float4(0.0, 1.0, 0.0, 1.0);
    verts[2].color = float4(0.0, 1.0, 0.0, 1.0);
    tris[0] = uint3(0, 1, 2);
}

[shader("fragment")]
float4 meshFragment(MeshVertex input) : SV_Target
{
    return input.color;
}
