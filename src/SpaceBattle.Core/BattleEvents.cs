namespace SpaceBattle.Core;

public enum BattleOrderKind
{
    Move,
    RotateClockwise,
    RotateCounterClockwise,
    Fire,
    Refuel
}

public readonly record struct BattleOrder(int PlayerId, int ShipId, OrderIdentifier Kind,
    int TankerShipId = 0, int TransferAmount = 0, string? Parameters = null)
{
    public static BattleOrder FromAgent(int playerId, AgentOrder order) =>
        new(playerId, order.ShipId, order.Kind, order.TankerShipId, order.TransferAmount, order.Parameters?.GetRawText());

    public static BattleOrder Move(int playerId, int shipId) =>
        new(playerId, shipId, nameof(BattleOrderKind.Move));

    public static BattleOrder RotateClockwise(int playerId, int shipId) =>
        new(playerId, shipId, nameof(BattleOrderKind.RotateClockwise));

    public static BattleOrder RotateCounterClockwise(int playerId, int shipId) =>
        new(playerId, shipId, nameof(BattleOrderKind.RotateCounterClockwise));

    public static BattleOrder Fire(int playerId, int shipId) =>
        new(playerId, shipId, nameof(BattleOrderKind.Fire));

    public static BattleOrder Refuel(int playerId, int shipId, int tankerShipId, int amount) =>
        new(playerId, shipId, nameof(BattleOrderKind.Refuel), tankerShipId, amount);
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
