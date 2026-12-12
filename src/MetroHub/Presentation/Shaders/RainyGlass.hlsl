#include "ShaderDim.inc.hlsl"
// RainyGlass.hlsl - Organic "Heartfelt" (ltffzl) Rain-on-Glass Backdrop Shader
// Uses s0 (sharp wallpaper) + s1 (pre-blurred wallpaper) for 2-tap glass smudge with unchanged drop physics.

sampler2D InputSampler   : register(s0);
sampler2D BlurredSampler : register(s1);
float4 FrameState   : register(c0); // X=Time (Bounded Modulo), Y=AspectRatio
float4 EffectParams : register(c1); // X=Speed (0.85), Y=RainDensity (1.0), Z=BlurScale (1.0), W=HasBlurredSampler (1.0/0.0)

float N21(float2 p)
{
    p = frac(p * float2(123.34, 345.45));
    p += dot(p, p + 34.345);
    return frac(p.x * p.y);
}

float3 N13(float p)
{
    float3 p3 = frac(float3(p, p, p) * float3(0.1031, 0.11369, 0.13787));
    p3 += dot(p3, p3.yzx + 19.19);
    return frac(float3((p3.x + p3.y) * p3.z, (p3.x + p3.z) * p3.y, (p3.y + p3.z) * p3.x));
}

float N(float t)
{
    return frac(sin(t * 12345.564) * 7658.76);
}

float Saw(float b, float t)
{
    return smoothstep(0.0, b, t) * smoothstep(1.0, b, t);
}

float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = N21(i);
    float b = N21(i + float2(1.0, 0.0));
    float c = N21(i + float2(0.0, 1.0));
    float d = N21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float2 DropLayer2(float2 uv, float t)
{
    float2 UV = uv;
    uv.y += t * 0.75;

    float2 a = float2(6.0, 1.0);
    float2 grid = a * 2.0;
    float2 id = floor(uv * grid);

    float colShift = N(id.x);
    uv.y += colShift;

    id = floor(uv * grid);
    float3 n = N13(id.x * 35.2 + id.y * 2376.1);
    float2 st = frac(uv * grid) - float2(0.5, 0.0);

    // Classic Heartfelt meandering wiggle path so drops wander organically instead of dropping straight.
    float x = n.x - 0.5;
    float y = UV.y * 20.0;
    float wiggle = sin(y + sin(y));
    x += wiggle * (0.5 - abs(x)) * (n.z - 0.5);
    x *= 0.58;

    float ti = frac(t + n.z);
    y = (Saw(0.85, ti) - 0.5) * 0.82 + 0.5;
    float2 p = float2(x, y);

    float d = length((st - p) * float2(1.25, a.x));
    float mainDrop = smoothstep(0.42, 0.0, d);

    float r = sqrt(smoothstep(1.0, y, st.y));
    float cd = abs(st.x - x);
    float trail = smoothstep(0.24 * r, 0.12 * r * r, cd);
    float trailFront = smoothstep(-0.02, 0.02, st.y - y);
    trail *= trailFront * r * r;

    // Small organic droplets left along the meandering trail wake.
    float yWake = UV.y;
    float trail2 = smoothstep(0.20 * r, 0.0, cd);
    float wakeMod = max(0.0, sin(yWake * (1.0 - yWake) * 120.0) - st.y) * trail2 * trailFront * n.z;
    float yCell = frac(yWake * 10.0) + (st.y - 0.5);
    float dd = length(st - float2(x, yCell));
    float droplets = smoothstep(0.28, 0.0, dd) * (0.55 + 0.45 * wakeMod);

    float m = mainDrop + droplets * r * trailFront;
    return float2(m, trail);
}

float StaticDrops(float2 uv, float t)
{
    uv *= 36.0;

    float2 id = floor(uv);
    uv = frac(uv) - 0.5;
    float3 n = N13(id.x * 107.45 + id.y * 3543.654);
    float2 p = (n.xy - 0.5) * 0.55;
    float d = length(uv - p);

    float fade = Saw(0.025, frac(t + n.z));
    return smoothstep(0.32, 0.0, d) * frac(n.z * 10.0) * fade;
}

// Returns float3(dropMask, trailMask, rawHeight) so normals sample continuous slopes without flat donut holes.
float3 Drops(float2 uv, float t, float l0, float l1, float l2)
{
    float2 m1 = DropLayer2(uv, t) * l1;
    float2 m2 = DropLayer2(uv * 1.75, t) * l2;
    float trail = saturate(max(m1.y, m2.y));

    float s = StaticDrops(uv, t) * l0 * (1.0 - smoothstep(0.10, 0.45, trail));

    float raw = s + m1.x + m2.x;
    float mask = smoothstep(0.28, 0.85, raw);

    return float3(mask, trail, raw);
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float aspect = FrameState.y > 0.1 ? FrameState.y : 1.7777778;
    float speed = EffectParams.x > 0.0 ? EffectParams.x : 0.85;
    float rainAmount = EffectParams.y > 0.0 ? saturate(EffectParams.y) : 1.0;
    float blurScale = EffectParams.z > 0.0 ? EffectParams.z : 1.0;

    float t = FrameState.x * 0.20 * speed;

    // Scale drop space by 1.85 so drops and meandering paths match realistic window-pane size.
    float2 dropUv = (uv - 0.5) * float2(aspect, -1.0) * 1.85;

    float staticDrops = smoothstep(-0.5, 1.0, rainAmount) * 1.4;
    float layer1 = smoothstep(0.25, 0.75, rainAmount);
    float layer2 = smoothstep(0.0, 0.5, rainAmount);

    float3 c = Drops(dropUv, t, staticDrops, layer1, layer2);

    // Sample gradient on continuous raw height (c.z) only inside droplets (~85% of pixels skip cx/cy).
    float2 n = float2(0.0, 0.0);
    [branch]
    if (c.x > 0.001)
    {
        float e = 0.0025;
        float cx = Drops(dropUv + float2(e, 0.0), t, staticDrops, layer1, layer2).z;
        float cy = Drops(dropUv + float2(0.0, e), t, staticDrops, layer1, layer2).z;
        n = float2(cx - c.z, -(cy - c.z)) * (0.38 * c.x);
        n.x /= max(aspect, 0.5);
    }

    // Organic low-frequency steam smudges on glass; drops & wiped wakes clear to crystal sharp (0 blur).
    float steamPatch = lerp(0.68, 1.08, ValueNoise(dropUv * 1.2 + float2(t * 0.015, 0.0)));
    float clearFactor = saturate(max(c.x, c.y * 1.15));
    float blurBlend = saturate(steamPatch * rainAmount * blurScale) * (1.0 - clearFactor);

    float2 sampleUv = clamp(uv + n, 0.002, 0.998);
    float3 sharpCol = tex2D(InputSampler, sampleUv).rgb;
    float3 col = sharpCol;

    if (EffectParams.w > 0.5 && blurBlend > 0.002)
    {
        float3 blurCol = tex2D(BlurredSampler, sampleUv).rgb;
        col = lerp(sharpCol, blurCol, blurBlend);
    }

    return ApplyShaderDim(col);
}
