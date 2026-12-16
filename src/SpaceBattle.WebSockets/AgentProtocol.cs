using System.Text.Json;
using System.Text.Json.Serialization;
using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

internal static class AgentProtocol
{
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter<BattleOrderKind>() }
    };

    [method: JsonConstructor]
    private readonly record struct Reply(int BattleId, int ReplyToStep, Guid MessageId, Order[] Orders);

    [method: JsonConstructor]
    private readonly record struct Order(BattleOrderKind Kind, int ShipId, int TankerShipId = 0, int TransferAmount = 0)
    {
        public BattleOrder Bind(int playerId) => Kind switch
        {
            BattleOrderKind.Move => BattleOrder.Move(playerId, ShipId),
            BattleOrderKind.RotateClockwise => BattleOrder.RotateClockwise(playerId, ShipId),
            BattleOrderKind.RotateCounterClockwise => BattleOrder.RotateCounterClockwise(playerId, ShipId),
            BattleOrderKind.Fire => BattleOrder.Fire(playerId, ShipId),
            BattleOrderKind.Refuel => BattleOrder.Refuel(playerId, ShipId, TankerShipId, TransferAmount),
            _ => throw new JsonException()
        };
    }

    public static byte[] Snapshot(int battleId, BattleSnapshot snapshot) =>
        JsonSerializer.SerializeToUtf8Bytes(new { Type = "Snapshot", BattleId = battleId, snapshot.Step, Snapshot = snapshot });

    public static byte[] Forward(ReadOnlySpan<byte> data, int battleId, int playerId, IReceiver receiver)
    {
        var reply = JsonSerializer.Deserialize<Reply>(data, Json);
        if (reply.BattleId != battleId || reply.MessageId == Guid.Empty || reply.Orders is null)
            throw new JsonException();

        var orders = Array.ConvertAll(reply.Orders, order => order.Bind(playerId));
        var receipt = receiver.Receive(battleId, playerId, reply.ReplyToStep, reply.MessageId, orders);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            Type = receipt.ToString(), reply.BattleId, reply.ReplyToStep, reply.MessageId
        });
    }
}
