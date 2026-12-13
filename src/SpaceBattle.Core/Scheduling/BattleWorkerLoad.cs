namespace SpaceBattle.Core;

public enum BattleWorkerState
{
    Available,
    Draining,
    Stopped
}

public sealed record BattleWorkerLoad(int WorkerId, BattleWorkerState State, int AssignedBattles,
    int ReadyBattles, int WaitingBattles, int QueueLength);
