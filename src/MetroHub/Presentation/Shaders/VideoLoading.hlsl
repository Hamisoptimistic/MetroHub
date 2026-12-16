#include "ShaderDim.inc.hlsl"
// VideoLoading (16-Dot Kinetic SDF Overlay for 180x180 ShaderHost)

sampler2D InputSampler : register(s0);
float4 FrameState : register(c0);      // X=Time, Y=AspectRatio
float4 AtmosphereColor : register(c3); // RGB=AccentColor
float4 Dots[16] : register(c4);        // X=PosX, Y=PosY, Z=Alpha, W=RadiusScale
float4 DotAccent[4] : register(c20);   // Packed AccentMix (4 dots per float4)

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 p = (uv - 0.5) * 1.25;
    float baseRadius = 0.042;
    float feather = 0.015;

    float3 dotRgb = float3(0.0, 0.0, 0.0);
    float dotAlpha = 0.0;
    float haloGlow = 0.0;

    [unroll]
    for (int i = 0; i < 16; ++i)
    {
        float4 dotData = Dots[i];
        float a = dotData.z;
        float rScale = dotData.w;
        float acc = DotAccent[i / 4][i % 4];

        if (a > 0.005 && rScale > 0.01)
        {
            float r = baseRadius * rScale;
            float d = length(p - dotData.xy);
            float m = (1.0 - smoothstep(r - feather, r + feather, d)) * a;

            float g = saturate(1.0 - d * 2.8);
            haloGlow += g * g * g * a * (0.045 + 0.055 * acc);

            float3 ink = lerp(float3(0.95, 0.96, 0.99), AtmosphereColor.rgb, acc);
            dotRgb = lerp(dotRgb, ink, saturate(m));
            dotAlpha = saturate(dotAlpha + m * (1.0 - dotAlpha));
        }
    }

    float2 edgeDist = abs(uv - 0.5) * 2.0;
    float edgeFade = 1.0 - smoothstep(0.84, 1.0, max(edgeDist.x, edgeDist.y));

    float3 haloTint = lerp(float3(0.85, 0.90, 1.0), AtmosphereColor.rgb, 0.35);
    float haloA = saturate(haloGlow) * edgeFade;
    float dotA = dotAlpha * edgeFade;

    float3 premulRgb = haloTint * haloA * (1.0 - dotA) + dotRgb * dotA;
    float finalA = saturate(dotA + haloA * (1.0 - dotA));
    float dim = saturate(DimState.x);
    return float4(premulRgb * dim, finalA * dim);
}
