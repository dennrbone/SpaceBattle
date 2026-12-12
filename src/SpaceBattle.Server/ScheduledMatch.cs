using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed class ScheduledMatch : IScheduledGame
{
    private readonly GameCommandQueue turns = new();
    private readonly TaskCompletionSource<BattleResultRecord> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SpaceBattleServer lobby;
    private readonly int battleId;
    private int remainingTurns;

    internal ScheduledMatch(SpaceBattleServer lobby, int battleId, int maxTurns)
    {
        this.lobby = lobby;
        this.battleId = battleId;
        remainingTurns = maxTurns;
        turns.Enqueue(new ActionCommand(Advance));
    }

    internal Task<BattleResultRecord> Completion => completion.Task;

    public bool ExecuteQuantum(int commandLimit, TimeSpan timeBudget) =>
        turns.ExecuteQuantum(commandLimit, timeBudget);

    private void Advance()
    {
        try
        {
            // Different workers can finish matches against the same lobby and rating table.
            lock (lobby)
            {
                var state = lobby.GetBattle(battleId).State;
                if (state == AssignedBattleState.Completed)
                {
                    completion.SetResult(lobby.GetBattleResult(battleId));
                    return;
                }

                if (state == AssignedBattleState.Assigned)
                    lobby.StartBattle(battleId);

                var step = lobby.ExecuteBattleTurn(battleId);
                if (step.Status != BattleStatus.InProgress)
                {
                    completion.SetResult(lobby.GetBattleResult(battleId));
                    return;
                }
            }

            if (--remainingTurns == 0)
            {
                completion.SetException(new InvalidOperationException("The match exceeded its turn limit."));
                return;
            }

            turns.Enqueue(new ActionCommand(Advance));
        }
        catch (Exception error)
        {
            completion.SetException(error);
        }
    }
}
