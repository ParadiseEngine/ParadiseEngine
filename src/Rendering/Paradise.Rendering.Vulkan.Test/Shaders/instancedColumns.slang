// One quad per instance, filling the instance's quarter-width column with that instance's color. SV_InstanceID
// must include the draw's first instance (WGSL semantics), so a draw of instances 2 and 3 paints columns 2 and 3.

struct VsIn
{
    float2 pos : POSITION;
};

struct VsOut
{
    float4 pos : SV_Position;
    float4 color : COLOR;
};

StructuredBuffer<float4> columnColors;

[shader("vertex")]
VsOut vs_main(VsIn input, uint instance : SV_InstanceID)
{
    VsOut o;
    float left = -1.0 + 0.5 * float(instance);
    o.pos = float4(left + input.pos.x * 0.5, input.pos.y * 2.0 - 1.0, 0.5, 1.0);
    o.color = columnColors[instance];
    return o;
}

[shader("fragment")]
float4 fs_main(VsOut input) : SV_Target
{
    return input.color;
}
