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

    private Func<BattleProgress, Task<bool>>? persistProgress;
    private PendingPublication? publication;
    private const int CodecRetries = 3;
    private int codecFailures;
    private volatile string? serializationFailure;
    internal bool PersistenceBlocked => serializationFailure is not null;
    internal Action<int, string, bool>? ReportSerializationFailure { get; set; }
    private Exception? commandFailure;
    private int committedEvents;
    private int committedBattleStep;
    private int committedRequestStep;
    private long committedTransactionId;
    private int committedPendingOrders;
    private bool committedFinish;
    private BattleScopeState? committedScope;

    internal bool SavesProgress => persistProgress is not null;

    internal void Restore(GameState state, Func<BattleProgress, Task<bool>>? persist)
    {
        managed = true;
        persistProgress = persist;
        committedScope = cycle!.Battle.Scope.CaptureRegistrations();
        committedEvents = state.Battle.Events.Length;
        committedBattleStep = state.Battle.Step;
        committedRequestStep = state.Cycle.PublishedSteps.LastOrDefault(-1);
        committedTransactionId = cycle.Battle.Transactions.LastTransactionId;
        committedPendingOrders = cycle.Battle.PendingOrders;
        committedFinish = state.EndReason.HasValue && state.Mailbox.Length == 0 &&
            state.Incoming.Length == 0 && committedPendingOrders == 0;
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
        if (serializationFailure is { } failure)
            throw new InvalidDataException(failure);
        try
        {
            return CaptureFrozen();
        }
        catch (InvalidDataException error)
        {
            RecordSerializationFailure(error);
            throw;
        }
    }

    private GameState CaptureFrozen() =>
        new(GameState.CurrentVersion, battleId, receipts.Player1Id, receipts.Player2Id, cycle!.Battle.Capture(),
            cycle.Capture(), SnapshotRequest, replyTimeout, frozenWait, pendingPacketCapacity, receipts.Capture(),
            mailbox.Select(packet => packet.Capture()).ToArray(), incoming.Select(packet => packet.Capture()).ToArray(), endReason,
            completedStep, player1Login, player2Login);

    private BattleSnapshotRequest? SnapshotRequest => Stopping ? null : publication?.Request ?? openRequest;

    // These cursors can be advanced by a full checkpoint at the same frozen boundary.
    internal void CheckpointSaved(GameState state)
    {
        lock (gate)
        {
            RequireFrozen();
            codecFailures = 0;
            committedEvents = state.Battle.Events.Length;
            committedBattleStep = state.Battle.Step;
            committedRequestStep = state.Cycle.PublishedSteps.LastOrDefault(-1);
            committedTransactionId = state.Battle.Transactions!.LastTransactionId;
            committedPendingOrders = state.Battle.CommandQueue!.Queue.Length;
            committedScope = state.Battle.Scope;
        }
    }

    private BattleProgress CaptureProgress(QueuedPacket? packet = null)
    {
        var active = cycle!;
        var battle = active.Battle;
        var frame = battle.Step == committedBattleStep
            && battle.Events.Count == committedEvents
            && battle.Transactions.LastTransactionId == committedTransactionId
            && battle.PendingOrders == committedPendingOrders
            ? null : battle.CaptureFrame(committedEvents, committedTransactionId);
        var scope = battle.Scope.CaptureRegistrations();
        lock (gate)
        {
            var replies = active.CaptureReplies();
            if (packet is not null)
                replies = [.. replies, packet.PlayerId];
            var request = SnapshotRequest;
            var opened = request?.Snapshot.Step > committedRequestStep ? request : null;
            return new BattleProgress(frame, committedEvents, active.OpenStep,
                active.RemainingTicks, replies, opened, endReason, completedStep,
                replies.Length == 2 ? null : frozenWait, mailbox.Count, incoming.Count + (packet is null ? 0 : 1),
                packet?.Capture(), ReferenceEquals(committedScope, scope) ? null : scope);
        }
    }

    /// <summary>Persists the candidate before exposing the accepted receipt to any caller.</summary>
    internal async Task<(ReplyReceipt Receipt, int? ExpectedStep)> ReceiveAtBoundaryAsync(int playerId, int step, Guid messageId,
        IReadOnlyList<BattleOrder> orders, Func<BattleProgress, Task<bool>> persist)
    {
        QueuedPacket? packet;
        lock (gate)
        {
            RequireFrozen();
            var receipt = CheckPacket(playerId, step, messageId, orders, out var expected, out packet, durableAdmission: true);
            if (packet is null)
                return (receipt, expected);
        }

        var progress = await SaveProgressAsync(packet, persist).ConfigureAwait(false);
        if (progress is null)
            return (ReplyReceipt.RetryLater, null);
        lock (gate)
        {
            MarkProgressSaved(progress);
            AcceptPacket(packet);
        }
        return (ReplyReceipt.Accepted, null);
    }

    private void MarkProgressSaved(BattleProgress progress)
    {
        codecFailures = 0;
        if (progress.Scope is not null)
            committedScope = progress.Scope;
        if (progress.Frame is { } frame)
        {
            committedEvents = progress.EventOffset + frame.Events.Length;
            committedBattleStep = frame.Step;
            committedTransactionId = frame.Transactions!.LastTransactionId;
            committedPendingOrders = frame.CommandQueue!.Queue.Length;
        }
        if (progress.OpenedRequest is { } opened)
            committedRequestStep = opened.Snapshot.Step;
    }

    private void BeginPublication(PendingPublication pending)
    {
        publication = pending;
        running = true;
        // The router and worker can move on while this battle waits for its own disk.
        _ = Task.Run(() => PersistPublicationAsync(pending));
    }

    private async Task<BattleProgress?> SaveProgressAsync(QueuedPacket? packet, Func<BattleProgress, Task<bool>> persist)
    {
        try
        {
            var progress = CaptureProgress(packet);
            return await persist(progress).ConfigureAwait(false) ? progress : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // A storage callback can report temporary unavailability by returning false or throwing.
            return null;
        }
        catch (Exception error)
        {
            // A background publication has no awaiting caller. Fail closed and let the
            // scheduler release the boundary even for unexpected serialization errors.
            RecordSerializationFailure(error);
            return null;
        }
    }

    // Capture runs either at a frozen boundary or with running set. In both cases
    // no other writer can enter until this attempt finishes.
    private void RecordSerializationFailure(Exception error)
    {
        var reason = error is InvalidDataException ? error.Message : $"Cannot persist progress ({error.GetType().Name}).";
        var retry = error.InnerException is PropertyCodecException && ++codecFailures <= CodecRetries;
        if (!retry)
        {
            serializationFailure = reason;
            // End local execution without closing receipts or publishing a battle result.
            completion.TrySetException(new InvalidDataException(reason));
        }
        if (!retry || codecFailures == 1)
            ReportSerializationFailure?.Invoke(cycle!.Battle.Step, reason, retry);
    }

    private async Task PersistPublicationAsync(PendingPublication pending)
    {
        var progress = await SaveProgressAsync(null, persistProgress!).ConfigureAwait(false);
        if (progress is null && !PersistenceBlocked)
        {
            var delay = TimeSpan.FromMilliseconds(50 << Math.Min(pending.Failures++, 4));
            await Task.Delay(delay, services!.Clock).ConfigureAwait(false);
        }

        lock (gate)
        {
            running = false;
            if (progress is not null)
            {
                MarkProgressSaved(progress);
                publication = null;
                if (pending.Request is null)
                    committedFinish = true;
                else if (!Stopping)
                    PublishRequest(pending.Request);
            }
            ScheduleReady();
        }
    }

    private void PublishRequest(BattleSnapshotRequest request)
    {
        services!.Snapshots.Enqueue(request);
        openRequest = request;
    }

    private sealed record PendingPublication(BattleSnapshotRequest? Request)
    {
        internal int Failures;
    }

    internal void Resume()
    {
        lock (gate)
            Unfreeze();
    }

    private void Unfreeze()
    {
        if (pause is null || PersistenceBlocked)
            return;
        pause.TrySetResult();
        pause = null;
        if (frozenWait is { } remaining && !Stopping)
            StartWait(remaining);
        frozenWait = null;
        ScheduleReady();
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
            forwarder = null;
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
