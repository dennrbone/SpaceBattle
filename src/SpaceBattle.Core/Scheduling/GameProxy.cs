namespace SpaceBattle.Core;

public enum BattleEndReason
{
    Natural,
    Stopped,
    ReplyTimeout,
    Faulted
}

internal sealed record BattleScheduleServices(Lazy<BattleDispatchThread> Router, IBattleSnapshotSink Snapshots,
    TimeProvider Clock, TimeSpan ReplyTimeout, Func<GameProxy, int, Task<bool>> RequestMove,
    Action<int, BattleReceipts> RememberClosed);

public sealed partial class GameProxy
{
    private readonly object gate = new();
    private readonly int battleId;
    private readonly int pendingPacketCapacity;
    private readonly Queue<QueuedPacket> incoming = new();
    private readonly Queue<QueuedPacket> mailbox = new();
    private readonly BattleReceipts receipts;
    private readonly TaskCompletionSource<BattleSnapshot> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private BattleScheduleServices? services;
    private BattleCycle? cycle;
    private BattleSnapshotRequest? openRequest;
    private BattleDispatchThread? owner;
    private Transfer? transfer;
    private ITimer? waitingTimer;
    private long waitingSince;
    private int completedStep;
    private readonly BattleTurn turn;
    private ForwardingProxy? forwarder;
    private bool queued;
    private bool finishing;
    private bool running;
    private BattleEndReason? endReason;

    internal GameProxy(int battleId, int player1Id, int player2Id, Battle battle, BattleDispatchThread? owner,
        BattleScheduleServices services, int pendingPacketCapacity)
    {
        this.battleId = battleId;
        turn = new BattleTurn(this);
        receipts = new BattleReceipts(player1Id, player2Id);
        this.owner = owner;
        this.services = services;
        this.pendingPacketCapacity = pendingPacketCapacity;
        replyTimeout = services.ReplyTimeout == Timeout.InfiniteTimeSpan ? null : services.ReplyTimeout;
        cycle = new BattleCycle(battle);
        completedStep = battle.Step;
        endReason = battle.Status != BattleStatus.InProgress ? BattleEndReason.Natural : null;
    }

    public Task<BattleSnapshot> Completion => completion.Task;

    internal ICommand? Forwarder => forwarder;

    public BattleEndReason? EndReason
    {
        get
        {
            lock (gate)
                return endReason;
        }
    }

    private bool Stopping => endReason.HasValue;

    internal void Start()
    {
        lock (gate)
            ScheduleReady();
    }

    internal bool IsParticipant(int playerId) => receipts.IsParticipant(playerId);

    internal Task<BattleFinished>? ObserveFinish(int playerId) => receipts.ObserveFinish(playerId);

    internal BattleSnapshotRequest? ReadOpenRequest()
    {
        lock (gate)
            return openRequest;
    }

    internal ReplyReceipt Receive(int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders,
        out int? expectedReplyToStep)
    {
        lock (gate)
        {
            var result = CheckPacket(playerId, replyToStep, messageId, orders, out expectedReplyToStep,
                out var packet, durableAdmission: false);
            if (packet is not null)
                AcceptPacket(packet);
            return result;
        }
    }

    private ReplyReceipt CheckPacket(int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders,
        out int? expectedReplyToStep, out QueuedPacket? accepted, bool durableAdmission)
    {
        expectedReplyToStep = null;
        accepted = null;
        if (receipts.Check(playerId, replyToStep, messageId, orders) is { } known)
            return known;
        if (PersistenceBlocked)
            return ReplyReceipt.RetryLater;
        if (waitingTimer is not null && ReplyTimeRemaining() <= TimeSpan.Zero)
            BeginStop(BattleEndReason.ReplyTimeout);
        if (Stopping)
            return ReplyReceipt.BattleClosed;
        if (detached || managed && !durableAdmission || publication is not null)
            return ReplyReceipt.RetryLater;

        var active = cycle!;
        var generation = active.CheckStep(replyToStep);
        if (generation != ReplyReceipt.Accepted)
        {
            expectedReplyToStep = active.OpenStep;
            return generation;
        }
        if (active.HasReplied(playerId))
            return ReplyReceipt.AlreadyReplied;
        var count = orders.Count;
        if (count > Receiver.MaxOrdersPerReply)
            return ReplyReceipt.TooManyOrders;
        if (durableAdmission && messageId == Guid.Empty)
            return ReplyReceipt.MessageIdConflict;
        if (incoming.Count >= pendingPacketCapacity)
            return ReplyReceipt.RetryLater;

        var packet = new BattleOrder[count];
        for (var index = 0; index < packet.Length; index++)
        {
            var order = orders[index];
            if (order.PlayerId != playerId)
                return ReplyReceipt.WrongOrderPlayer;
            if (!active.Battle.Accepts(order))
                return ReplyReceipt.InvalidOrder;
            packet[index] = order;
        }

        accepted = new QueuedPacket(playerId, replyToStep, messageId, packet);
        return ReplyReceipt.Accepted;
    }

    private void AcceptPacket(QueuedPacket packet)
    {
        incoming.Enqueue(packet);
        receipts.Accept(packet);
        cycle!.RecordReply(packet.PlayerId);
        if (cycle.BothReplied)
        {
            CancelWait();
            frozenWait = null;
        }
        // A freeze or pending handoff retains the accepted suffix in Incoming.
        if (pause is not null || transfer is not null)
            return;
        if (forwarder is null)
        {
            DeliverToOwner();
            ScheduleReady();
        }
        else
            forwarder.Signal();
    }

    /// <summary>Returns false if the battle closes, the worker retires, or another transfer is pending.</summary>
    public Task<bool> MoveToAsync(int workerIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(workerIndex);
        return Volatile.Read(ref services)?.RequestMove(this, workerIndex) ?? Task.FromResult(false);
    }

    internal Task<bool> MoveToAsync(BattleDispatchThread target)
    {
        lock (gate)
        {
            if (detached || Stopping || transfer is not null)
                return Task.FromResult(false);
            if (owner == target)
                return Task.FromResult(true);
            return BeginTransfer(target);
        }
    }

    internal async Task VacateAsync(BattleDispatchThread source, BattleDispatchThread target)
    {
        Task<bool>? moving;
        lock (gate)
        {
            if (transfer?.Target == source)
            {
                CancelTransfer();
                ScheduleReady();
            }
            if (owner != source)
                return;

            moving = Stopping ? null : transfer?.Completion.Task ?? BeginTransfer(target);
        }

        // A transfer can fail here only because the battle closed. Wait for its accepted packets to drain.
        if (moving is null || !await moving.ConfigureAwait(false))
            await ((Task)Completion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    internal (BattleDispatchThread? Owner, bool Ready, bool Waiting) ReadLoad()
    {
        lock (gate)
            return (owner, queued, !Stopping && cycle is { IsReady: false });
    }

    private Task<bool> BeginTransfer(BattleDispatchThread target)
    {
        transfer = new Transfer(target, forwarder ?? new ForwardingProxy(this));
        ScheduleReady();
        return transfer.Completion.Task;
    }

    /// <summary>Closes admission and drains already accepted packets at a boundary without further ticks.</summary>
    public Task<BattleSnapshot> StopAsync()
    {
        lock (gate)
        {
            if (detached || PersistenceBlocked)
                return Completion;
            Unfreeze();
            if (!Stopping)
                BeginStop(BattleEndReason.Stopped);
            return Completion;
        }
    }

    private void BeginStop(BattleEndReason reason)
    {
        StopAccepting(reason);
        ScheduleReady();
    }

    private void DeliverToOwner()
    {
        while (incoming.TryDequeue(out var packet))
            mailbox.Enqueue(packet);
    }

    private void ScheduleReady()
    {
        if (running || queued || services is null)
            return;
        if (transfer is { } move)
        {
            move.Proxy.Signal();
            return;
        }
        if (PauseAtBoundary() || PersistenceBlocked)
            return;
        if (publication is { } pending)
        {
            BeginPublication(pending);
            return;
        }
        if (incoming.Count != 0)
        {
            if (forwarder is not null)
            {
                forwarder.Signal();
                return;
            }
            // Resuming an unmoved battle, or cancelling its first handoff.
            DeliverToOwner();
        }
        finishing = Stopping && mailbox.Count == 0 && !cycle!.HasPendingOrders;
        if (finishing && persistProgress is not null && !committedFinish)
        {
            BeginPublication(new PendingPublication(null));
            return;
        }
        if (!Stopping && !cycle!.IsReady)
            return;

        queued = true;
        owner!.Post(turn);
    }

    private void FinishBattle()
    {
        if (endReason == BattleEndReason.Faulted)
        {
            ReleaseBattle(null);
            completion.SetException(commandFailure ?? new InvalidOperationException("The restored battle ended with a fault."));
        }
        else
        {
            var result = cycle!.Battle.GetSnapshot();
            ReleaseBattle(result);
            completion.SetResult(result);
        }
    }

    private void ExecuteQuantum()
    {
        BattleCycle active;
        BattleOrder[][] packets;
        bool advance, close;
        lock (gate)
        {
            queued = false;
            running = true;
            if (transfer is not null || pause is not null || incoming.Count != 0)
                return;
            if (finishing)
            {
                running = false;
                FinishBattle();
                return;
            }
            active = cycle!;
            active.Battle.Scope.RefreshRegistrations();
            if (!Stopping && active.OpenStep is null)
            {
                var snapshot = active.Battle.GetSnapshot();
                var request = new BattleSnapshotRequest(battleId, receipts.Player1Id, receipts.Player2Id, snapshot);
                if (persistProgress is not null)
                {
                    active.Open(snapshot.Step);
                    publication = new PendingPublication(request);
                    return;
                }
                PublishRequest(request);
                active.Open(snapshot.Step);
                return;
            }

            advance = !Stopping && active.RemainingTicks > 0;
            close = active.BothReplied;
            packets = mailbox.Select(packet => packet.Orders).ToArray();
            mailbox.Clear();
        }

        active.Execute(packets, advance);
        lock (gate)
        {
            completedStep = active.Battle.Step;
            active.FinishQuantum(advance, close);
            if (close)
                openRequest = null;
            if (active.Battle.Status != BattleStatus.InProgress)
                StopAccepting(BattleEndReason.Natural);
            else if (!Stopping && !active.IsReady)
                StartWait();
        }
    }

    private void StartWait(TimeSpan? remaining = null)
    {
        var host = services!;
        var timeout = remaining ?? replyTimeout;
        if (timeout is null)
            return;

        waitingDuration = timeout.Value;
        waitingSince = host.Clock.GetTimestamp();
        waitingTimer = host.Clock.CreateTimer(static state => ((GameProxy)state!).OnWaitElapsed(), this,
            waitingDuration, Timeout.InfiniteTimeSpan);
    }

    private TimeSpan ReplyTimeRemaining() => waitingDuration - services!.Clock.GetElapsedTime(waitingSince);

    private void OnWaitElapsed()
    {
        lock (gate)
        {
            if (waitingTimer is not { } timer)
                return;
            var remaining = ReplyTimeRemaining();
            if (remaining > TimeSpan.Zero)
            {
                // A timer may fire early or a callback from a previous wait may already have been queued.
                timer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
                return;
            }

            BeginStop(BattleEndReason.ReplyTimeout);
        }
    }

    private void CancelWait()
    {
        waitingTimer?.Dispose();
        waitingTimer = null;
    }

    private void StopAccepting(BattleEndReason reason)
    {
        endReason ??= reason;
        openRequest = null;
        CancelWait();
        CancelTransfer();
    }

    private void CancelTransfer()
    {
        transfer?.Completion.SetResult(false);
        transfer = null;
    }

    private void ReleaseBattle(BattleSnapshot? snapshot)
    {
        if (!managed)
            cycle = null;
        pause?.TrySetResult();
        owner = null;
        forwarder = null;
        var host = services!;
        Volatile.Write(ref services, null);
        host.RememberClosed(battleId, receipts);
        receipts.Finish(new BattleFinished(battleId, completedStep, snapshot, endReason!.Value));
    }

    private sealed record Transfer(BattleDispatchThread Target, ForwardingProxy Proxy)
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
