// Two dependent compute steps for the async-compute tests: one adds to a buffer, the other doubles it into another.

RWStructuredBuffer<uint> stepValues;
RWStructuredBuffer<uint> stepDoubled;

[shader("compute")]
[numthreads(64, 1, 1)]
void stepAdd(uint3 id : SV_DispatchThreadID)
{
    stepValues[id.x] += id.x + 1;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void stepDouble(uint3 id : SV_DispatchThreadID)
{
    stepDoubled[id.x] = stepValues[id.x] * 2;
}
