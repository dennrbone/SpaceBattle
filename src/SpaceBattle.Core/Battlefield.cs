namespace SpaceBattle.Core;

public readonly record struct Vector2D(int X, int Y);

internal sealed class Battlefield
{
    public Battlefield(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
    }

    public int Width { get; }
    public int Height { get; }

    public bool Contains(long x, long y) => x >= 0 && x < Width && y >= 0 && y < Height;
}
