namespace SpaceBattle.Core;

public sealed class GameProxy
{
    private readonly object gate = new();
    private readonly BattleDispatchThread[] workers;
    private readonly BattleDispatchThread router;
    private readonly IBattleSnapshotSink snapshots;
    private readonly int battleId;
    private readonly int player1Id;
    private readonly int player2Id;
    private readonly int pendingPacketCapacity;
    private readonly Queue<BattleOrder[]> incoming = new();
    private readonly Queue<BattleOrder[]> mailbox = new();
    private readonly HashSet<(int PlayerId, Guid MessageId)> accepted = [];
    private readonly TaskCompletionSource<BattleSnapshot> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private BattleCycle? cycle;
    private int owner;
    private Transfer? transfer;
    private bool routeQueued;
    private bool queued;
    private bool running;
    private bool stopping;

    internal GameProxy(int battleId, int player1Id, int player2Id, Battle battle, int owner,
        BattleDispatchThread[] workers, BattleDispatchThread router, IBattleSnapshotSink snapshots, int pendingPacketCapacity)
    {
        this.battleId = battleId;
        this.player1Id = player1Id;
        this.player2Id = player2Id;
        this.owner = owner;
        this.workers = workers;
        this.router = router;
        this.snapshots = snapshots;
        this.pendingPacketCapacity = pendingPacketCapacity;
        cycle = new BattleCycle(battle);
        stopping = battle.Status != BattleStatus.InProgress;
    }

    public Task<BattleSnapshot> Completion => completion.Task;

    internal void Start()
    {
        lock (gate)
            RequestRoute();
    }

    internal ReplyReceipt Receive(int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders)
    {
        lock (gate)
        {
            if (playerId != player1Id && playerId != player2Id)
                return ReplyReceipt.NotParticipant;

            var identity = (playerId, messageId);
            if (accepted.Contains(identity))
                return ReplyReceipt.Accepted;
            if (stopping)
                return ReplyReceipt.BattleClosed;

            var active = cycle!;
            var generation = active.CheckStep(replyToStep);
            if (generation != ReplyReceipt.Accepted)
                return generation;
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
            accepted.Add(identity);
            active.RecordReply(playerId);
            RequestRoute();
            return ReplyReceipt.Accepted;
        }
    }

    /// <summary>Returns false if the battle closes or a previous transfer is still pending.</summary>
    public Task<bool> MoveToAsync(int workerIndex)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)workerIndex, (uint)workers.Length, nameof(workerIndex));
        lock (gate)
        {
            if (stopping || transfer is not null)
                return Task.FromResult(false);
            if (owner == workerIndex)
                return Task.FromResult(true);

            transfer = new Transfer(workerIndex);
            RequestRoute();
            return transfer.Completion.Task;
        }
    }

    /// <summary>Closes admission and drains already accepted packets at a boundary without further ticks.</summary>
    public Task<BattleSnapshot> StopAsync()
    {
        lock (gate)
        {
            if (!stopping)
            {
                StopAccepting();
                RequestRoute();
            }
            return Completion;
        }
    }

    // All scheduling and admission state is protected by gate. Only the owner executes the core.
    private void RequestRoute()
    {
        if (routeQueued)
            return;

        routeQueued = true;
        router.Post(this);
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

                owner = move.WorkerIndex;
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
        if (stopping && mailbox.Count == 0)
        {
            if (cycle is { } finished)
            {
                completion.SetResult(finished.Battle.GetSnapshot());
                cycle = null;
            }
            return;
        }
        if (!stopping && !cycle!.IsReady)
            return;

        queued = true;
        workers[owner].Post(this);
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
                if (!stopping && active.OpenStep is null)
                {
                    var snapshot = active.Battle.GetSnapshot();
                    snapshots.Enqueue(new BattleSnapshotRequest(battleId, player1Id, player2Id, snapshot));
                    active.Open(snapshot.Step);
                    running = false;
                    ScheduleReady();
                    return;
                }

                advance = !stopping && active.RemainingTicks > 0;
                close = active.BothReplied;
                packets = mailbox.ToArray();
                mailbox.Clear();
            }

            active.Execute(packets, advance);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                running = false;
                StopAccepting();
                incoming.Clear();
                mailbox.Clear();
                cycle = null;
                completion.SetException(error);
            }
            return;
        }

        lock (gate)
        {
            active.FinishQuantum(advance, close);
            if (active.Battle.Status != BattleStatus.InProgress)
                StopAccepting();
            running = false;
            ScheduleReady();
        }
    }

    private void StopAccepting()
    {
        stopping = true;
        transfer?.Completion.SetResult(false);
        transfer = null;
    }

    private sealed record Transfer(int WorkerIndex)
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
