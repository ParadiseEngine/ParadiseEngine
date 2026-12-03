// A deliberately slow full-screen pass and a trivial one, for the pass-timing tests.

struct Varyings
{
    float4 position : SV_Position;
};

[shader("vertex")]
Varyings vsMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.5, 1.0);
    return output;
}

// Thousands of dependent transcendental steps per pixel: work no compiler folds away.
[shader("fragment")]
float4 fsHeavy(Varyings input) : SV_Target
{
    float a = input.position.x * 0.001;
    float b = input.position.y * 0.001;
    for (int i = 0; i < 4096; i++)
    {
        a = sin(a + b) * 1.0001 + cos(b);
        b = a * 0.5 + 0.25;
    }
    return float4(frac(a), frac(b), 0.0, 1.0);
}

[shader("fragment")]
float4 fsLight(Varyings input) : SV_Target
{
    return float4(0.0, 0.0, 1.0, 1.0);
}
