// Shared live wallpaper dim multiplier bound by MetroShaderEffect (c28.x = 1.0 - WallpaperDimOpacity).
float4 DimState : register(c28);

float4 ApplyShaderDim(float3 rgb)
{
    return float4(saturate(rgb) * saturate(DimState.x), 1.0);
}
