namespace SpaceBattle.Core;

public enum BattleOrderKind
{
    Move,
    RotateClockwise,
    RotateCounterClockwise,
    Fire,
    Refuel
}

public readonly record struct BattleOrder
{
    private BattleOrder(int playerId, int shipId, BattleOrderKind kind, int tankerShipId = 0, int transferAmount = 0)
    {
        PlayerId = playerId;
        ShipId = shipId;
        Kind = kind;
        TankerShipId = tankerShipId;
        TransferAmount = transferAmount;
    }

    public int PlayerId { get; }
    public int ShipId { get; }
    public BattleOrderKind Kind { get; }
    public int TankerShipId { get; }
    public int TransferAmount { get; }

    public static BattleOrder FromAgent(int playerId, AgentOrder order) =>
        new(playerId, order.ShipId, order.Kind, order.TankerShipId, order.TransferAmount);

    public static BattleOrder Move(int playerId, int shipId) =>
        new(playerId, shipId, BattleOrderKind.Move);

    public static BattleOrder RotateClockwise(int playerId, int shipId) =>
        new(playerId, shipId, BattleOrderKind.RotateClockwise);

    public static BattleOrder RotateCounterClockwise(int playerId, int shipId) =>
        new(playerId, shipId, BattleOrderKind.RotateCounterClockwise);

    public static BattleOrder Fire(int playerId, int shipId) =>
        new(playerId, shipId, BattleOrderKind.Fire);

    public static BattleOrder Refuel(int playerId, int shipId, int tankerShipId, int amount) =>
        new(playerId, shipId, BattleOrderKind.Refuel, tankerShipId, amount);
}

public readonly record struct OrderOutcome(BattleOrder Order, OrderResult Result)
{
    public bool Succeeded => Result == OrderResult.Executed;
}

public enum BattleEventKind
{
    BattleObjectsCreated,
    BattleStarted,
    OrderReceived,
    OrderRejected,
    ShipPositionChanged,
    ShipDirectionChanged,
    RocketFired,
    FuelTransferred,
    MeteoriteSpawned,
    MeteoriteMoved,
    CollisionDetected,
    ShipDisabled,
    WinnerDetermined,
    BattleDrawn
}

public sealed record BattleEvent(
    BattleEventKind Kind,
    int? PlayerId = null,
    int? ShipId = null,
    int? SecondaryShipId = null,
    int? ObjectId = null,
    Vector2D? Position = null,
    int? Amount = null,
    OrderResult? RejectionReason = null);
