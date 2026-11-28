namespace SpaceBattle.Core;

public sealed class Ship : IMovingObject
{
    internal Ship(int playerId, Vector2D position, Vector2D velocity, int fuel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fuel);
        PlayerId = playerId;
        Position = position;
        Velocity = velocity;
        Fuel = fuel;
    }

    public int PlayerId { get; }
    public Vector2D Position { get; internal set; }
    public Vector2D Velocity { get; }
    public int Fuel { get; internal set; }

    Vector2D IMovingObject.Position
    {
        get => Position;
        set => Position = value;
    }
}
