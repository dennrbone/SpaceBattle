namespace SpaceBattle.Core;

public enum BattleEndReason
{
    Natural,
    Stopped,
    ReplyTimeout,
    Faulted
}

internal sealed record BattleScheduleServices(BattleDispatchThread Router, IBattleSnapshotSink Snapshots,
    TimeProvider Clock, TimeSpan ReplyTimeout, Func<GameProxy, int, Task<bool>> RequestMove,
    Action<int, BattleReceipts> RememberClosed);

public sealed class GameProxy
{
    private readonly object gate = new();
    private readonly int battleId;
    private readonly int pendingPacketCapacity;
    private readonly Queue<BattleOrder[]> incoming = new();
    private readonly Queue<BattleOrder[]> mailbox = new();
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
    private bool routeQueued;
    private bool queued;
    private bool running;
    private BattleEndReason? endReason;

    internal GameProxy(int battleId, int player1Id, int player2Id, Battle battle, BattleDispatchThread owner,
        BattleScheduleServices services, int pendingPacketCapacity)
    {
        this.battleId = battleId;
        receipts = new BattleReceipts(player1Id, player2Id);
        this.owner = owner;
        this.services = services;
        this.pendingPacketCapacity = pendingPacketCapacity;
        cycle = new BattleCycle(battle);
        completedStep = battle.Step;
        endReason = battle.Status != BattleStatus.InProgress ? BattleEndReason.Natural : null;
    }

    public Task<BattleSnapshot> Completion => completion.Task;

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
            RequestRoute();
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
            expectedReplyToStep = null;
            if (receipts.Check(playerId, replyToStep, messageId, orders) is { } known)
                return known;
            if (waitingTimer is not null && ReplyTimeRemaining() <= TimeSpan.Zero)
                BeginStop(BattleEndReason.ReplyTimeout);
            if (Stopping)
                return ReplyReceipt.BattleClosed;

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
            if (incoming.Count >= pendingPacketCapacity)
                return ReplyReceipt.RetryLater;

            var packet = new BattleOrder[count];
            for (var index = 0; index < packet.Length; index++)
            {
                var order = orders[index];
                if (order.PlayerId != playerId)
                    return ReplyReceipt.WrongOrderPlayer;
                packet[index] = order;
            }

            incoming.Enqueue(packet);
            receipts.Accept(playerId, replyToStep, messageId, packet);
            active.RecordReply(playerId);
            if (active.BothReplied)
                CancelWait();
            RequestRoute();
            return ReplyReceipt.Accepted;
        }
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
            if (Stopping || transfer is not null)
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
                RequestRoute();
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
            return (owner, queued, !Stopping && cycle!.IsReady == false);
    }

    private Task<bool> BeginTransfer(BattleDispatchThread target)
    {
        transfer = new Transfer(target);
        RequestRoute();
        return transfer.Completion.Task;
    }

    /// <summary>Closes admission and drains already accepted packets at a boundary without further ticks.</summary>
    public Task<BattleSnapshot> StopAsync()
    {
        lock (gate)
        {
            if (!Stopping)
                BeginStop(BattleEndReason.Stopped);
            return Completion;
        }
    }

    private void BeginStop(BattleEndReason reason)
    {
        StopAccepting(reason);
        RequestRoute();
    }

    // All scheduling and admission state is protected by gate. Only the owner executes the core.
    private void RequestRoute()
    {
        if (routeQueued)
            return;

        routeQueued = true;
        services!.Router.Post(this);
    }

    internal void Route()
    {
        lock (gate)
        {
            routeQueued = false;
            if (transfer is { } move)
            {
                if (running || queued)
                    return;

                owner = move.Target;
                transfer = null;
                move.Completion.SetResult(true);
            }

            while (incoming.TryDequeue(out var packet))
                mailbox.Enqueue(packet);

            ScheduleReady();
        }
    }

    private void ScheduleReady()
    {
        if (running || queued)
            return;
        if (transfer is not null || incoming.Count != 0)
        {
            // A route may already have yielded to the old owner, even if the transfer was just canceled.
            RequestRoute();
            return;
        }
        if (Stopping && mailbox.Count == 0)
        {
            if (cycle is { } finished)
            {
                var result = finished.Battle.GetSnapshot();
                ReleaseBattle(result);
                completion.SetResult(result);
            }
            return;
        }
        if (!Stopping && !cycle!.IsReady)
            return;

        queued = true;
        owner!.Post(this);
    }

    internal void RunQuantum()
    {
        BattleCycle active;
        BattleOrder[][] packets;
        bool advance, close;
        try
        {
            lock (gate)
            {
                queued = false;
                if (transfer is not null || incoming.Count != 0)
                {
                    RequestRoute();
                    return;
                }

                running = true;
                active = cycle!;
                if (!Stopping && active.OpenStep is null)
                {
                    var snapshot = active.Battle.GetSnapshot();
                    var request = new BattleSnapshotRequest(battleId, receipts.Player1Id, receipts.Player2Id, snapshot);
                    services!.Snapshots.Enqueue(request);
                    active.Open(snapshot.Step);
                    openRequest = request;
                    running = false;
                    ScheduleReady();
                    return;
                }

                advance = !Stopping && active.RemainingTicks > 0;
                close = active.BothReplied;
                packets = mailbox.ToArray();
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
                running = false;
                ScheduleReady();
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                running = false;
                endReason = BattleEndReason.Faulted;
                StopAccepting(BattleEndReason.Faulted);
                incoming.Clear();
                mailbox.Clear();
                ReleaseBattle(null);
                completion.SetException(error);
            }
        }
    }

    private void StartWait()
    {
        var host = services!;
        if (host.ReplyTimeout == Timeout.InfiniteTimeSpan)
            return;

        waitingSince = host.Clock.GetTimestamp();
        waitingTimer = host.Clock.CreateTimer(static state => ((GameProxy)state!).OnWaitElapsed(), this,
            host.ReplyTimeout, Timeout.InfiniteTimeSpan);
    }

    private TimeSpan ReplyTimeRemaining() => services!.ReplyTimeout - services.Clock.GetElapsedTime(waitingSince);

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
        cycle = null;
        owner = null;
        var host = services!;
        Volatile.Write(ref services, null);
        host.RememberClosed(battleId, receipts);
        receipts.Finish(new BattleFinished(battleId, completedStep, snapshot, endReason!.Value));
    }

    private sealed record Transfer(BattleDispatchThread Target)
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
