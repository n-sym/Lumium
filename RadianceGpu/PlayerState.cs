namespace RadianceCascadesTML.Gpu;

public sealed class PlayerState
{
    public float X = 192f;
    public float Y = 76f;
    public float Width = 1.35f;
    public float Height = 2.5f;
    public int Facing = 1;
    public bool LanternOn;

    public static PlayerState Create(float spawnX = 192f, float spawnY = 76f) => new()
    {
        X = spawnX,
        Y = spawnY,
    };
}
