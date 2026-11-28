namespace SpaceBattle.Core;

public sealed class Ship
{
    internal Ship(int playerId, Vector2D position, Vector2D velocity, int fuel)
        : this(0, playerId, position, Math.Atan2(velocity.Y, velocity.X), double.Hypot(velocity.X, velocity.Y), fuel)
    {
    }

    internal Ship(
        int id,
        int playerId,
        Vector2D position,
        double direction,
        double speed,
        int fuel,
        int rockets = 0,
        bool isTanker = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fuel);
        ArgumentOutOfRangeException.ThrowIfNegative(rockets);
        Id = id;
        PlayerId = playerId;
        IsTanker = isTanker;
        Item.SetValue(nameof(PlayerId), playerId);
        Position = position;
        Item.SetValue(nameof(Direction), direction);
        Item.SetValue("Speed", speed);
        Fuel = fuel;
        Rockets = rockets;
    }

    public int Id { get; }
    public int PlayerId { get; }
    public bool IsTanker { get; }
    public bool IsActive { get; internal set; } = true;
    internal IGameItem Item { get; } = new GameItem();

    public Vector2D Position
    {
        get => (Vector2D)Item.GetValue(nameof(Position));
        internal set => Item.SetValue(nameof(Position), value);
    }

    public double Direction => (double)Item.GetValue(nameof(Direction));

    public Vector2D Velocity => CalculateVelocity(Item);

    public int Fuel
    {
        get => (int)Item.GetValue(nameof(Fuel));
        internal set => Item.SetValue(nameof(Fuel), value);
    }

    public int Rockets
    {
        get => (int)Item.GetValue(nameof(Rockets));
        internal set => Item.SetValue(nameof(Rockets), value);
    }

    internal ShipSnapshot ToSnapshot() =>
        new(Id, PlayerId, Position, Direction, Velocity, Fuel, Rockets, IsTanker, IsActive);

    internal static Vector2D CalculateVelocity(IGameItem item)
    {
        var direction = (double)item.GetValue(nameof(Direction));
        var speed = (double)item.GetValue("Speed");
        var (sin, cos) = Math.SinCos(direction);
        return new Vector2D(checked((int)Math.Round(cos * speed)), checked((int)Math.Round(sin * speed)));
    }
}
