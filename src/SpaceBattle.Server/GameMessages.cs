using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed record AgentOrders(int GameId, int PlayerId, int ReplyToStep, Guid MessageId, BattleOrder[] Orders);

internal interface IServerMessage;

internal sealed record GameSnapshot(int GameId, int Step, BattleSnapshot Snapshot) : IServerMessage
{
    public string Type => "battleSnapshot";
}

internal sealed record OrdersReceipt(
    int GameId,
    int ReplyToStep,
    Guid MessageId,
    string Status,
    string? Reason = null,
    int? ExpectedReplyToStep = null) : IServerMessage
{
    public string Type => "ordersReceipt";

    internal static OrdersReceipt Accepted(AgentOrders message) =>
        new(message.GameId, message.ReplyToStep, message.MessageId, "accepted");

    internal static OrdersReceipt RetryLater(AgentOrders message) =>
        new(message.GameId, message.ReplyToStep, message.MessageId, "retryLater");

    internal static OrdersReceipt Rejected(AgentOrders message, string reason, int? expectedStep = null) =>
        new(message.GameId, message.ReplyToStep, message.MessageId, "rejected", reason, expectedStep);
}

internal readonly record struct OrderCommand(
    [property: System.Text.Json.Serialization.JsonRequired] BattleOrderKind Kind,
    [property: System.Text.Json.Serialization.JsonRequired] int ShipId,
    int TankerShipId,
    int TransferAmount)
{
    internal static OrderCommand From(BattleOrder order) =>
        new(order.Kind, order.ShipId, order.TankerShipId, order.TransferAmount);

    internal BattleOrder ToBattleOrder(int playerId) => Kind switch
    {
        BattleOrderKind.Move => BattleOrder.Move(playerId, ShipId),
        BattleOrderKind.RotateClockwise => BattleOrder.RotateClockwise(playerId, ShipId),
        BattleOrderKind.RotateCounterClockwise => BattleOrder.RotateCounterClockwise(playerId, ShipId),
        BattleOrderKind.Fire => BattleOrder.Fire(playerId, ShipId),
        _ => BattleOrder.Refuel(playerId, ShipId, TankerShipId, TransferAmount)
    };
}
