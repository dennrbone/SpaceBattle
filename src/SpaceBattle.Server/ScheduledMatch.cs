using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed class ScheduledMatch : IScheduledGame
{
    private readonly GameCommandQueue turns = new();
    private readonly TaskCompletionSource<BattleResultRecord> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SpaceBattleServer lobby;
    private readonly int battleId;
    private readonly TimeSpan turnInterval;
    private readonly Func<IScheduledGame, Task<bool>> schedule;
    private int remainingTurns;

    internal ScheduledMatch(SpaceBattleServer lobby, int battleId, int maxTurns, TimeSpan turnInterval,
        Func<IScheduledGame, Task<bool>> schedule)
    {
        this.lobby = lobby;
        this.battleId = battleId;
        this.turnInterval = turnInterval;
        this.schedule = schedule;
        remainingTurns = maxTurns;
        if (turnInterval == TimeSpan.Zero)
            turns.Enqueue(new ActionCommand(Advance));
    }

    internal Task<BattleResultRecord> Completion => completion.Task;

    public bool ExecuteQuantum(int commandLimit, TimeSpan timeBudget)
    {
        if (turnInterval == TimeSpan.Zero)
            return turns.ExecuteQuantum(commandLimit, timeBudget);

        Advance();
        return false;
    }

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

            if (turnInterval == TimeSpan.Zero)
                turns.Enqueue(new ActionCommand(Advance));
            else
                _ = ResumeAsync();
        }
        catch (Exception error)
        {
            completion.SetException(error);
        }
    }

    private async Task ResumeAsync()
    {
        try
        {
            await Task.Delay(turnInterval);
            while (!await schedule(this))
                await Task.Delay(turnInterval);
        }
        catch (Exception error)
        {
            completion.SetException(error);
        }
    }
}
