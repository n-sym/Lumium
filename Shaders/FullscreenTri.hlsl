// Fullscreen triangle vertex shader (3 vertices, no vertex buffer / input layout).
// Renders directly to a bound RTV (e.g. screenTarget1) to eliminate the CS ScreenOut -> CopyResource blit.
float4 VSMain(uint vid : SV_VertexID) : SV_Position
{
    float2 uv = float2((vid << 1) & 2, vid & 2);
    return float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}
