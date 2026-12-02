// A position-only red triangle for the cull-mode and winding tests.

struct VsIn
{
    float3 p : POSITION;
};

[shader("vertex")]
float4 vsMain(VsIn input) : SV_Position
{
    return float4(input.p, 1.0);
}

[shader("fragment")]
float4 fsRed() : SV_Target
{
    return float4(1.0, 0.0, 0.0, 1.0);
}
