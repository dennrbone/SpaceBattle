namespace SpaceBattle.Core;

public sealed class Ship
{
    internal Ship(int playerId, Vector2D position, Vector2D velocity, int fuel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fuel);
        PlayerId = playerId;
        Position = position;
        Item.SetValue("Direction", Math.Atan2(velocity.Y, velocity.X));
        Item.SetValue("Speed", double.Hypot(velocity.X, velocity.Y));
        Fuel = fuel;
    }

    public int PlayerId { get; }
    internal IGameItem Item { get; } = new GameItem();

    public Vector2D Position
    {
        get => (Vector2D)Item.GetValue(nameof(Position));
        internal set => Item.SetValue(nameof(Position), value);
    }

    public Vector2D Velocity => VelocityStrategy.Calculate(Item);

    public int Fuel
    {
        get => (int)Item.GetValue(nameof(Fuel));
        internal set => Item.SetValue(nameof(Fuel), value);
    }
}
