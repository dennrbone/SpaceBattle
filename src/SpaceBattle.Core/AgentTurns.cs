using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpaceBattle.Core;

[method: JsonConstructor]
public sealed record AgentOrder(int ShipId, string Kind, int TankerShipId = 0, int TransferAmount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Parameters = null)
{
    public AgentOrder(int ShipId, BattleOrderKind Kind, int TankerShipId = 0, int TransferAmount = 0)
        : this(ShipId, Kind.ToString(), TankerShipId, TransferAmount) { }
}
