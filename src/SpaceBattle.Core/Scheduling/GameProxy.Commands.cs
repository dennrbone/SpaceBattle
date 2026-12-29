namespace SpaceBattle.Core;

public sealed partial class GameProxy
{
    // Both destinations use the same dispatcher. Only this command may enter the battle Scope.
    private sealed class BattleTurn(GameProxy game) : ICommand
    {
        public void Execute()
        {
            try
            {
                // queued pins the owner and cycle until the scoped command takes the gate.
                var scope = game.cycle!.Battle.Scope;
                new InSeparateScopeCommand(scope, new ActionCommand(game.ExecuteQuantum)).Execute();
                lock (game.gate)
                {
                    // A handoff is safe only after the previous thread's Scope has been restored.
                    game.running = false;
                    game.ScheduleReady();
                }
            }
            catch (Exception error)
            {
                lock (game.gate)
                {
                    game.running = false;
                    game.endReason = BattleEndReason.Faulted;
                    game.StopAccepting(BattleEndReason.Faulted);
                    game.incoming.Clear();
                    game.mailbox.Clear();
                    game.commandFailure = error;
                    if (game.persistProgress is not null)
                        game.BeginPublication(new PendingPublication(null));
                    else
                        game.FinishBattle();
                }
            }
        }
    }

    // One hop from the original receiver entry, regardless of how often the owner changes.
    // The command never retains a worker, a packet or a copy of the simulation.
    private sealed class ForwardingProxy(GameProxy game) : ICommand
    {
        private bool posted;

        internal void Signal()
        {
            if (posted)
                return;
            posted = true;
            game.services!.Router.Value.Post(this);
        }

        public void Execute()
        {
            lock (game.gate)
            {
                posted = false;
                if (game.transfer is { } move && move.Proxy == this)
                {
                    // An earlier delivery may already be queued when a new move is requested.
                    // The owner will signal again on leaving the quantum.
                    if (game.running || game.queued)
                        return;
                    // Retirement can mark the destination before VacateAsync visits this game.
                    if (move.Target.Draining)
                    {
                        game.CancelTransfer();
                        game.ScheduleReady();
                        return;
                    }
                    game.owner = move.Target;
                    game.forwarder = this;
                    game.transfer = null;
                    move.Completion.SetResult(true);
                }
                if (game.forwarder != this || game.PauseAtBoundary())
                    return;

                game.DeliverToOwner();
                game.ScheduleReady();
            }
        }
    }
}
