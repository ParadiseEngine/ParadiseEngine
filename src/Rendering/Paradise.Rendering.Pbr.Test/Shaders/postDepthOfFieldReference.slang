// Depth of field as it was before its samples followed the radius: 64 at any. DepthOfFieldSampleTests puts it in the place of
// the engine's postEffects, whose bindings and entry points it has, to compare the two.
struct PostUniforms
{
    float4 output;
    float4 renderSize;
    float4 a;
    float4 b;
    float4 c;
    float4 d;
    float4 e;
    column_major float4x4 inverseProjection;
};

[[vk::binding(0, 0)]] Texture2D<float4> sourceColor;
[[vk::binding(1, 0)]] SamplerState linearSampler;
[[vk::binding(2, 0)]] ConstantBuffer<PostUniforms> post;
[[vk::binding(3, 0)]] Texture2D<float> prepassDepthTexture;
[[vk::binding(4, 0)]] Texture2D<float4> motionTexture;
[[vk::binding(5, 0)]] Texture2D<float4> colorLut;

struct Varyings
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
Varyings postVertex(uint id : SV_VertexID)
{
    float2 p = float2((id << 1) & 2, id & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.0, 1.0);
    output.uv = float2(p.x, 1.0 - p.y);
    return output;
}

float3 colorAt(float2 uv)
{
    return sourceColor.SampleLevel(linearSampler, uv, 0.0).rgb;
}

int2 pixelAt(float2 uv)
{
    return clamp(int2(uv * post.renderSize.xy), int2(0), int2(post.renderSize.xy) - 1);
}

float depthAt(float2 uv)
{
    float d = prepassDepthTexture.Load(int3(pixelAt(uv), 0));
    float4 view = mul(post.inverseProjection, float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, d, 1.0));
    return abs(view.z / max(abs(view.w), 1e-7));
}

float cocAt(float2 uv)
{
    return clamp(post.a.y * (1.0 - post.a.x / max(depthAt(uv), 0.001)), -post.a.z, post.a.z);
}

[ForceInline]
float4 reference(Varyings input)
{
    float centerCoc = cocAt(input.uv);
    float3 sum = colorAt(input.uv);
    float total = 1.0;
    // A fixed aperture disk allows near CoCs to spread over in-focus backgrounds as well as
    // gathering the center's far blur. It cannot reconstruct color hidden behind an occluder.
    for (int i = 0; i < 64; i++)
    {
        float radius = sqrt((float(i) + 0.5) / 64.0) * post.a.z;
        float angle = float(i) * 2.39996323;
        float2 uv = input.uv + float2(cos(angle), sin(angle)) * radius * post.output.zw;
        if (any(uv < 0.0) || any(uv > 1.0)) continue;
        float sampleCoc = cocAt(uv);
        float cover = sampleCoc < -0.5 ? -sampleCoc : max(centerCoc, 0.0);
        // A zero CoC has no aperture coverage, even inside the one-pixel filter fringe.
        float weight = cover > 0.0001 ? saturate(cover - radius + 1.0) : 0.0;
        // A sharply focused foreground must not be pulled across a defocused background.
        if (sampleCoc >= -0.5 && sampleCoc < centerCoc - 1.0) weight = 0.0;
        sum += colorAt(uv) * weight;
        total += weight;
    }
    return float4(sum / total, 1.0);
}

[shader("fragment")]
float4 depthOfFieldFragment(Varyings input) : SV_Target { return reference(input); }

[shader("fragment")]
float4 depthOfField32Fragment(Varyings input) : SV_Target { return reference(input); }

[shader("fragment")]
float4 depthOfField16Fragment(Varyings input) : SV_Target { return reference(input); }

[shader("fragment")]
float4 depthOfField8Fragment(Varyings input) : SV_Target { return reference(input); }

// The engine's other effects, which a replacement must have and no frame here draws.
[shader("fragment")]
float4 motionBlurFragment(Varyings input) : SV_Target { return float4(colorAt(input.uv), 1.0); }

[shader("fragment")]
float4 colorGradingFragment(Varyings input) : SV_Target { return float4(colorAt(input.uv), 1.0); }

[shader("fragment")]
float4 lensDistortionFragment(Varyings input) : SV_Target { return float4(colorAt(input.uv), 1.0); }

[shader("fragment")]
float4 chromaticAberrationFragment(Varyings input) : SV_Target { return float4(colorAt(input.uv), 1.0); }

[shader("fragment")]
float4 vignetteFragment(Varyings input) : SV_Target { return float4(colorAt(input.uv), 1.0); }

[shader("fragment")]
float4 filmGrainFragment(Varyings input) : SV_Target { return float4(colorAt(input.uv), 1.0); }

[shader("fragment")]
float4 sharpeningFragment(Varyings input) : SV_Target { return float4(colorAt(input.uv), 1.0); }
