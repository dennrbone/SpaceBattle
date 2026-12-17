namespace SpaceBattle.Core;

public sealed record AgentOrder(int ShipId, BattleOrderKind Kind, int TankerShipId = 0, int TransferAmount = 0);

public sealed partial class SpaceBattleServer
{
    public AuthSession? FindSession(Guid token) => sessions.GetValueOrDefault(token);

    public BattleSubscription? SubscribeAgent(AuthSession session, int battleId, IBattleObserver observer)
    {
        using var guard = turnGate.EnterScope();
        var playerId = RequirePlayerId(session);
        if (!battles.TryGetValue(battleId, out var host)
            || host.State != AssignedBattleState.Running
            || (host.Player1Id != playerId && host.Player2Id != playerId))
            return null;

        return SubscribeToBattle(battleId, observer);
    }
}
