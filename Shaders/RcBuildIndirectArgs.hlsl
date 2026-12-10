// Option A2: Converts HardCountBuf element count into DispatchIndirect (groupsX, 1, 1)
// for compacted Pass 2:
//   shift = 3 (8 pixels/group): 12-lane 3-warp cooperative Bary3 M1P2 ([numthreads(96, 1, 1)])
//   shift = 4 (16 pixels/group): 4-lane cooperative fallback M1P2 ([numthreads(64, 1, 1)])
cbuffer StepU : register(b1)
{
    float4 S_Ints; // x = pixelsPerGroupShift (3 or 4)
};

ByteAddressBuffer HardCountBuf      : register(t0);
RWByteAddressBuffer OutIndirectArgs : register(u0);

[numthreads(1, 1, 1)]
void main()
{
    uint count = HardCountBuf.Load(0);
    uint shift = (S_Ints.x > 3.5) ? 4u : 3u;
    uint mask = (1u << shift) - 1u;
    uint groupsX = (count + mask) >> shift;
    OutIndirectArgs.Store3(0, uint3(groupsX, 1u, 1u));
}
