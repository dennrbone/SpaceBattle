namespace SpaceBattle.Core;

public enum BattleStatus
{
    InProgress,
    Won,
    Draw
}

public sealed class Rocket
{
    private readonly BattleScope scope;

    internal Rocket(BattleScope scope, int id, int ownerPlayerId, Vector2D position, double direction, double speed)
    {
        this.scope = scope;
        Id = id;
        OwnerPlayerId = ownerPlayerId;
        Item = new GameItem($"Rocket:{id}");
        Item.SetValue("Position", position);
        Item.SetValue("Direction", direction);
        Item.SetValue("Speed", speed);
    }

    public int Id { get; }
    public int OwnerPlayerId { get; }
    internal IGameItem Item { get; }
    public Vector2D Position => (Vector2D)Item.GetValue("Position");
    public double Direction => (double)Item.GetValue("Direction");
    public Vector2D Velocity => scope.Resolve<Vector2D>("IMovingObject.Velocity", Item);

    internal ProjectileSnapshot ToSnapshot() => new(Id, OwnerPlayerId, Position, Direction, Velocity);
}

public sealed class Meteorite
{
    private readonly BattleScope scope;

    internal Meteorite(BattleScope scope, int id, Vector2D position, double direction, double speed)
    {
        this.scope = scope;
        Id = id;
        Item = new GameItem($"Meteorite:{id}");
        Item.SetValue("Position", position);
        Item.SetValue("Direction", direction);
        Item.SetValue("Speed", speed);
    }

    public int Id { get; }
    internal IGameItem Item { get; }
    public Vector2D Position => (Vector2D)Item.GetValue("Position");
    public double Direction => (double)Item.GetValue("Direction");
    public Vector2D Velocity => scope.Resolve<Vector2D>("IMovingObject.Velocity", Item);

    internal MeteoriteSnapshot ToSnapshot() => new(Id, Position, Direction, Velocity);
}

public sealed record ShipSnapshot(
    int ShipId,
    int PlayerId,
    Vector2D Position,
    double Direction,
    Vector2D Velocity,
    int Fuel,
    int Rockets,
    bool IsTanker,
    bool IsActive);

public sealed record ProjectileSnapshot(
    int Id,
    int OwnerPlayerId,
    Vector2D Position,
    double Direction,
    Vector2D Velocity);

public sealed record MeteoriteSnapshot(
    int Id,
    Vector2D Position,
    double Direction,
    Vector2D Velocity);

public sealed record BattleSnapshot(
    int Width,
    int Height,
    int Step,
    BattleStatus Status,
    int? WinnerPlayerId,
    IReadOnlyList<ShipSnapshot> Ships,
    IReadOnlyList<ProjectileSnapshot> Rockets,
    IReadOnlyList<MeteoriteSnapshot> Meteorites);

public readonly record struct BattleStepResult(int Step, BattleStatus Status, int? WinnerPlayerId);
