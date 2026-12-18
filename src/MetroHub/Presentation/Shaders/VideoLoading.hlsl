// VideoLoading (Kinetic Ring SDF Overlay for 360x360 supersampled ShaderHost)

sampler2D InputSampler : register(s0);
float4 FrameState : register(c0);      // X=Time, Y=AspectRatio
float4 AtmosphereColor : register(c3); // RGB=AccentColor

float circle(float2 uv, float blur)
{
    return smoothstep(0.0, blur, 1.0 - length(uv));
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 p = float2(uv.x - 0.5, 0.5 - uv.y);

    float circleWhite = circle(p * 2.45, 1.0);
    float circleBlack = circle(p * 2.86, 0.7);
    float c = (circleWhite - circleBlack) * 6.0;

    float t = FrameState.x * 5.0;
    c -= circle(float2(p.x - sin(t) * 0.85, 1.8 * p.y - cos(t) * 0.65) * 0.8, 1.0);
    c = max(c, 0.0);

    float3 accent = AtmosphereColor.rgb;
    float3 midTint = lerp(accent, float3(1.0, 1.0, 1.0), 0.45);

    float3 col = c * accent;
    col += smoothstep(0.2, 0.7, c) * midTint;
    col += smoothstep(0.4, 0.55, c);
    col = saturate(col);

    float2 edgeDist = abs(uv - 0.5) * 2.0;
    float edgeFade = 1.0 - smoothstep(0.84, 1.0, max(edgeDist.x, edgeDist.y));
    col *= edgeFade;

    float alpha = saturate(max(col.r, max(col.g, col.b)));
    return float4(col, alpha);
}
