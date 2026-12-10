namespace SpaceBattle.Core;

public interface IPlayerProgram
{
    IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot);
}
