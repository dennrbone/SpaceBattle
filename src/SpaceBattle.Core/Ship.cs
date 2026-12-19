namespace SpaceBattle.Core;

public sealed class Ship
{
    private readonly BattleScope scope;

    internal Ship(BattleScope scope, int id, int playerId, Vector2D position, Vector2D velocity, int fuel)
        : this(scope, id, playerId, position, Math.Atan2(velocity.Y, velocity.X), double.Hypot(velocity.X, velocity.Y), fuel)
    {
    }

    internal Ship(
        BattleScope scope,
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
        this.scope = scope;
        Id = id;
        PlayerId = playerId;
        IsTanker = isTanker;
        Item = new GameItem($"Ship:{id}");
        Item.SetValue(nameof(PlayerId), playerId);
        Position = position;
        Item.SetValue("BaseDirection", direction);
        Item.SetValue("DirectionStep", 0);
        Item.SetValue(nameof(Direction), direction);
        Item.SetValue("Speed", speed);
        Fuel = fuel;
        Rockets = rockets;
    }

    public int Id { get; }
    public int PlayerId { get; }
    public bool IsTanker { get; }
    public bool IsActive { get; internal set; } = true;
    internal IGameItem Item { get; }

    public Vector2D Position
    {
        get => (Vector2D)Item.GetValue(nameof(Position));
        internal set => Item.SetValue(nameof(Position), value);
    }

    public double Direction => (double)Item.GetValue(nameof(Direction));

    public Vector2D Velocity => scope.Resolve<Vector2D>("IMovingObject.Velocity", Item);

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
}
