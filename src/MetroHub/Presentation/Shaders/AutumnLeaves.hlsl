#include "ShaderDim.inc.hlsl"
// AutumnLeaves (Drifting Autumn Leaf Carpet) for MetroHub
// Optimized for Direct3D 9 ps_3_0:
// - Front-to-back layer early-out (Mid LeafLayer -> Back LeafLayer)
// - Unified layer loop so Leaf() compiles once in the entire shader
// - Rotation-invariant bounding circle, annulus culls, and branchless small-angle Taylor trig
// - Vectorized body+stem capsule distances, SIMD float4 vein smoothsteps, precomputed background

sampler2D InputSampler : register(s0);
float4 FrameState   : register(c0); // X=Time (Bounded Modulo), Y=AspectRatio
float4 EffectParams : register(c1); // X=Speed (1.0), Y=Brightness (1.0)

static const float TWO_PI = 6.28318530718;
static const float3 BG = float3(0.98948431, 0.39107420, 0.0); // GetPaletteColor(0.05) * 0.5

// Blue channel coefficients b.z and c.z are 0, so only RG cosines are needed.
float3 GetPaletteColor(float t)
{
    float2 rg = float2(1.25, 0.61) + float2(1.00, 0.20) * cos(TWO_PI * (float2(5.00, 1.70) * t + float2(0.63, 0.00)));
    return float3(rg, 0.0);
}

float N21(float2 p)
{
    float3 a = frac(p.xyx * float3(213.897, 653.453, 253.098));
    a += dot(a, a.yzx + 79.76);
    return frac((a.x + a.y) * a.z);
}

float2 Rotate2D(float2 p, float angle)
{
    float s, c;
    sincos(angle, s, c);
    return float2(p.x * c - p.y * s, p.x * s + p.y * c);
}

float Leaf(float2 p)
{
    float ax = abs(p.x);
    if (ax > 0.0915 || p.y < -0.3075 || p.y > 0.3045)
        return 0.0;

    // Vectorized capsule distances for body ([-0.3, 0.3]) and stem ([-0.3, 0.2])
    float2 dy = p.y - clamp(p.y.xx, -0.3, float2(0.3, 0.2));
    float2 dPair = sqrt(p.x * p.x + dy * dy);
    float d = dPair.x;

    float ur = saturate(abs(p.y - 0.03) * (1.0 / 0.3));
    float r = 0.09 - 0.089 * (ur * ur * (3.0 - 2.0 * ur));

    float body = 0.0;
    float strand = 0.0;

    if (d < r + 0.001)
    {
        float tm = saturate(0.5 - 500.0 * (d - r));
        float m = tm * tm * (3.0 - 2.0 * tm);

        float x = (0.9 * ax) / r;
        float2 rt = sqrt(float2(saturate(x), saturate(1.0 - x)));
        float wave = rt.x + x * (1.0 - rt.x - rt.y);

        float sideOffset = p.x >= 0.0 ? 243.75 : -243.75;
        float y = (p.y - wave * 0.2) * 20.0 + sideOffset;
        float id = floor(y + 20.0);
        float n = frac(sin(id * 564.32) * 763.0);
        body = m * (0.4 + 0.5 * n);

        // SIMD float4 smoothstep for strand bands; saturate() naturally zeros outside [0.02, 0.9] x [-0.3, 0.3]
        float4 sArgs = float4(abs(frac(y) - 0.5) - 0.4, x - 0.9, x - 0.02, abs(p.y) - 0.3);
        float4 sT = saturate(float4(0.0, 0.5, 0.5, 0.5) + float4(10.0, -500.0, 500.0, -500.0) * sArgs);
        sT = sT * sT * (3.0 - 2.0 * sT);
        strand = (sT.x * sT.y) * (sT.z * sT.w);
    }

    float tst = saturate(0.5 - 500.0 * (dPair.y + (p.y - 0.3) * 0.01));
    float stem = tst * tst * (3.0 - 2.0 * tst);

    return max(body, max(stem, strand));
}

float ScrewLeaf(float2 p, float rand)
{
    float2 q = float2(p.x, p.y + 0.45);
    float d2 = dot(q, q);
    if (d2 < 0.020 || d2 > 0.572)
        return 0.0;

    float d = d2 * rsqrt(d2);
    // rand is in [0, 1), so 4-term Taylor sin(rand) is exact to < 3e-6 without range reduction
    float r2 = rand * rand;
    float sinRand = rand * (1.0 + r2 * (-0.1666667 + r2 * (0.0083333 - 0.0001984 * r2)));

    // |th| <= 0.378 rad on the leaf annulus -> Taylor sin/cos is accurate to < 4e-6
    float th = sinRand * (0.5 * d);
    float th2 = th * th;
    float s = th * (1.0 + th2 * (-0.1666667 + 0.0083333 * th2));
    float c = 1.0 + th2 * (-0.5 + 0.0416667 * th2);
    float2 qr = float2(q.x * c - q.y * s, q.x * s + q.y * c);
    return Leaf(float2(qr.x, qr.y - 0.45));
}

float3 LeafLayer(float2 uv)
{
    float2 gindex = floor(uv);
    float2 cellUv = frac(uv) - 0.5;

    float3 col = float3(0.0, 0.0, 0.0);
    float2 offs = float2(-1.0, -1.0);

    [loop]
    for (int i = 0; i < 9; ++i)
    {
        float rand = N21(gindex + offs);
        float2 posOffset = float2(rand, frac(rand * 34.32)) - 0.5;
        float2 inuv = cellUv + posOffset - offs;

        // Rotation-invariant squared radius bound: any twisted leaf pixel satisfies dot(p0, p0) <= 0.145
        if (dot(inuv, inuv) <= 3.625)
        {
            float leaf = ScrewLeaf(Rotate2D(inuv * 0.2, rand * 6.28), rand);
            if (leaf > 0.0)
            {
                col = lerp(col, leaf * GetPaletteColor(rand), leaf);
            }
        }

        offs.x += 1.0;
        if (offs.x > 1.5)
        {
            offs.x = -1.0;
            offs.y += 1.0;
        }
    }

    return col;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float speed = EffectParams.x > 0.0 ? EffectParams.x : 1.0;
    float brightness = EffectParams.y > 0.0 ? EffectParams.y : 1.0;
    float aspect = FrameState.y > 0.1 ? FrameState.y : (16.0 / 9.0);
    float t = FrameState.x * speed;

    // Convert WPF top-down [0,1] UV to Shadertoy aspect-centered Y-up coordinates
    float2 p = float2((uv.x - 0.5) * aspect, 0.5 - uv.y);

    // Midground and background drifting leaf carpet in a unified loop; early-out on midground hit
    float3 outCol = float3(0.0, 0.0, 0.0);
    float2 baseUv = p * 13.0;

    [loop]
    for (int layer = 0; layer < 2; ++layer)
    {
        float2 layerOffset = layer == 0 ? (t * 0.11 + 100.0).xx : (t * 0.10).xx;
        float3 layerCol = LeafLayer(baseUv + layerOffset);
        float layerGain = layer == 0 ? 0.68 : 0.50;
        outCol = (layerCol + BG) * layerGain;
        if (max(layerCol.r, layerCol.g) > 0.0)
            break;
    }

    return ApplyShaderDim(outCol * brightness);
}
