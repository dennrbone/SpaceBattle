namespace SpaceBattle.Core;

public readonly record struct Vector2D(int X, int Y);

internal sealed class Battlefield
{
    private readonly int width;
    private readonly int height;

    public Battlefield(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        this.width = width;
        this.height = height;
    }

    public bool Contains(long x, long y) => x >= 0 && x < width && y >= 0 && y < height;
}
