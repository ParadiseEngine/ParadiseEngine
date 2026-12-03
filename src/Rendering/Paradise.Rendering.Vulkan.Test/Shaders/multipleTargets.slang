// A fullscreen triangle writing a different color to each of three attachments.

struct Varyings
{
    float4 position : SV_Position;
};

struct Targets
{
    float4 red : SV_Target0;
    float4 green : SV_Target1;
    float4 blue : SV_Target2;
};

[shader("vertex")]
Varyings vsMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.5, 1.0);
    return output;
}

[shader("fragment")]
Targets fsTargets()
{
    Targets output;
    output.red = float4(1.0, 0.0, 0.0, 1.0);
    output.green = float4(0.0, 1.0, 0.0, 1.0);
    output.blue = float4(0.0, 0.0, 1.0, 1.0);
    return output;
}
