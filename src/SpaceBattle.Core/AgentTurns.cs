namespace SpaceBattle.Core;

public sealed record AgentOrder(int ShipId, BattleOrderKind Kind, int TankerShipId = 0, int TransferAmount = 0);

public sealed partial class SpaceBattleServer
{
    public AuthSession? FindSession(Guid token) => sessions.GetValueOrDefault(token);
}
