namespace SpaceBattle.Core;

public sealed partial class GameProxy
{
    private TaskCompletionSource? pause;
    private TimeSpan? replyTimeout;
    private TimeSpan? frozenWait;
    private TimeSpan waitingDuration;
    private bool managed;
    private bool detached;
    private string? player1Login;
    private string? player2Login;

    internal void Restore(GameState state)
    {
        managed = true;
        cycle!.Restore(state.Cycle);
        player1Login = state.Player1Login;
        player2Login = state.Player2Login;
        replyTimeout = state.ReplyTimeout;
        frozenWait = state.WaitRemaining;
        if (state.OpenRequest is { } request)
        {
            var snapshot = request.Snapshot;
            openRequest = request with
            {
                Snapshot = snapshot with
                {
                    Ships = Array.AsReadOnly(snapshot.Ships.ToArray()),
                    Rockets = Array.AsReadOnly(snapshot.Rockets.ToArray()),
                    Meteorites = Array.AsReadOnly(snapshot.Meteorites.ToArray())
                }
            };
        }
        endReason = state.EndReason;
        completedStep = state.CompletedStep;
        foreach (var packet in state.Accepted)
            receipts.Accept(QueuedPacket.Restore(packet));
        foreach (var packet in state.Mailbox)
            mailbox.Enqueue(QueuedPacket.Restore(packet));
        foreach (var packet in state.Incoming)
            incoming.Enqueue(QueuedPacket.Restore(packet));

        pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pause.SetResult();
    }

    // Called before publishing this proxy in the Receiver.
    internal void AssignRestoredOwner(BattleDispatchThread worker) => owner = worker;

    /// <summary>Pauses execution at a quantum boundary and freezes any active reply deadline.</summary>
    internal Task FreezeAsync()
    {
        lock (gate)
        {
            if (detached || cycle is null)
                throw new InvalidOperationException("The scheduler no longer owns this battle.");
            if (pause is not null)
                return pause.Task;

            pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
            PauseAtBoundary();
            return pause.Task;
        }
    }

    private bool PauseAtBoundary()
    {
        if (pause is null)
            return false;
        if (!running && !queued && !pause.Task.IsCompleted)
        {
            if (waitingTimer is not null)
            {
                var remaining = ReplyTimeRemaining();
                if (remaining <= TimeSpan.Zero)
                    StopAccepting(BattleEndReason.ReplyTimeout);
                else
                {
                    frozenWait = remaining;
                    CancelWait();
                }
            }
            pause.TrySetResult();
        }
        return true;
    }

    internal GameState CaptureState()
    {
        lock (gate)
            RequireFrozen();
        // The server holds its per-battle admission gate for the entire frozen operation.
        return CaptureFrozen();
    }

    private GameState CaptureFrozen() =>
        new(GameState.CurrentVersion, battleId, receipts.Player1Id, receipts.Player2Id, cycle!.Battle.Capture(),
            cycle.Capture(), openRequest, replyTimeout, frozenWait, pendingPacketCapacity, receipts.Capture(),
            mailbox.Select(packet => packet.Capture()).ToArray(), incoming.Select(packet => packet.Capture()).ToArray(), endReason,
            completedStep, player1Login, player2Login);

    /// <summary>Persists the candidate before exposing the accepted receipt to any caller.</summary>
    internal async Task<(ReplyReceipt Receipt, int? ExpectedStep)> ReceiveAtBoundaryAsync(int playerId, int step, Guid messageId,
        IReadOnlyList<BattleOrder> orders, Func<GameState, Task> persist)
    {
        QueuedPacket? packet;
        lock (gate)
        {
            RequireFrozen();
            var receipt = CheckPacket(playerId, step, messageId, orders, out var expected, out packet, durableAdmission: true);
            if (packet is null)
                return (receipt, expected);
        }

        var prior = CaptureFrozen();
        var data = packet.Capture();
        int[] replies = [.. prior.Cycle.RepliedPlayers, playerId];
        var candidate = prior with
        {
            Accepted = [.. prior.Accepted, data],
            Incoming = [.. prior.Incoming, data],
            Cycle = prior.Cycle with { RepliedPlayers = replies },
            WaitRemaining = replies.Length == 2 ? null : prior.WaitRemaining
        };

        await persist(candidate).ConfigureAwait(false);
        lock (gate)
            AcceptPacket(packet);
        return (ReplyReceipt.Accepted, null);
    }

    internal void Resume()
    {
        lock (gate)
            Unfreeze();
    }

    private void Unfreeze()
    {
        if (pause is null)
            return;
        pause.TrySetResult();
        pause = null;
        if (frozenWait is { } remaining && !Stopping)
            StartWait(remaining);
        frozenWait = null;
        RequestRoute();
    }

    internal void Detach()
    {
        lock (gate)
        {
            RequireFrozen();
            detached = true;
            CancelTransfer();
            services = null;
            owner = null;
            cycle = null;
            openRequest = null;
            incoming.Clear();
            mailbox.Clear();
            completion.TrySetCanceled();
        }
    }

    private void RequireFrozen()
    {
        if (pause?.Task.IsCompletedSuccessfully != true || running || queued || detached)
            throw new InvalidOperationException("The battle must be frozen at a quantum boundary.");
    }
}
