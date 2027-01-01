using System.Collections.Concurrent;

namespace SpaceBattle.Core;

public sealed class BattleScheduler : IDisposable
{
    public static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultClosedBattleRetention = TimeSpan.FromMinutes(10);
    public const int DefaultMaxClosedBattles = 1024;

    private readonly object lifecycle = new();
    private readonly SemaphoreSlim retirement = new(1, 1);
    private readonly ConcurrentDictionary<int, GameProxy> games = new();
    private readonly ClosedBattleHistory closed;
    internal Lazy<BattleDispatchThread> Router { get; } = new(() => new BattleDispatchThread("Battle router"));
    private readonly SortedDictionary<int, Worker> workers = new();
    private readonly BattleScheduleServices services;
    private readonly int pendingPacketCapacity;
    private int nextWorkerId;
    private bool disposed;

    public BattleScheduler(int workerCount, IBattleSnapshotSink snapshots, int pendingPacketCapacity = 2,
        BattleScopeParent? scopeParent = null, TimeProvider? timeProvider = null,
        TimeSpan? closedBattleRetention = null, int maxClosedBattles = DefaultMaxClosedBattles)
        : this(workerCount, snapshots, DefaultReplyTimeout, timeProvider ?? TimeProvider.System,
            pendingPacketCapacity, scopeParent, closedBattleRetention, maxClosedBattles)
    {
    }

    public BattleScheduler(int workerCount, IBattleSnapshotSink snapshots, TimeSpan replyTimeout,
        TimeProvider timeProvider, int pendingPacketCapacity = 2, BattleScopeParent? scopeParent = null,
        TimeSpan? closedBattleRetention = null, int maxClosedBattles = DefaultMaxClosedBattles)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pendingPacketCapacity);
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (replyTimeout != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(replyTimeout, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(replyTimeout, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        }
        var retention = closedBattleRetention ?? DefaultClosedBattleRetention;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero, nameof(closedBattleRetention));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxClosedBattles);

        this.pendingPacketCapacity = pendingPacketCapacity;
        ScopeParent = scopeParent ?? BattleScopeParent.Default;
        closed = new ClosedBattleHistory(timeProvider, retention, maxClosedBattles);
        Receiver = new Receiver(games, closed);
        services = new BattleScheduleServices(Router, snapshots, timeProvider, replyTimeout, MoveBattleAsync, RememberClosed);
        for (var index = 0; index < workerCount; index++)
            CreateWorker();
    }

    public Receiver Receiver { get; }
    public int ClosedBattleCount => closed.Count;
    internal BattleScopeParent ScopeParent { get; }

    public int PruneClosedBattles() => closed.Prune();

    /// <summary>Transfers exclusive use of a prepared battle to the scheduler.</summary>
    public GameProxy StartBattle(int battleId, int player1Id, int player2Id, Battle battle, int? workerIndex = null)
    {
        ArgumentNullException.ThrowIfNull(battle);
        ArgumentOutOfRangeException.ThrowIfEqual(player1Id, player2Id);
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (games.ContainsKey(battleId) || closed.IsRetired(battleId))
                throw new InvalidOperationException("The battle ID is already registered.");

            Worker owner;
            if (workerIndex is int id)
            {
                if (!workers.TryGetValue(id, out owner!) || owner.Draining)
                    throw new ArgumentOutOfRangeException(nameof(workerIndex), "The worker is not available.");
            }
            else
            {
                owner = SelectWorker(battleId, workers.Values.Where(worker => !worker.Draining).ToArray());
            }

            battle.ClaimForScheduling();
            var proxy = new GameProxy(battleId, player1Id, player2Id, battle, owner.Dispatch, services, pendingPacketCapacity);
            games.TryAdd(battleId, proxy);
            proxy.Start();
            return proxy;
        }
    }

    public GameProxy RestoreBattle(GameState state,
        IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? strategies = null) =>
        RestoreBattle(state, strategies, null, null);

    public GameProxy RestoreBattle(GameState state,
        IReadOnlyDictionary<string, CollisionStrategyRegistration>? versionedStrategies) =>
        RestoreBattle(state, null, null, versionedStrategies);

    internal GameProxy RestoreBattle(GameState state,
        IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? strategies, Func<BattleProgress, Task<bool>>? persist,
        IReadOnlyDictionary<string, CollisionStrategyRegistration>? versionedStrategies = null)
    {
        var battle = state.Restore(strategies, scopeParent: ScopeParent, versionedStrategies: versionedStrategies);
        battle.ClaimForScheduling(restoring: true);
        var proxy = new GameProxy(state.BattleId, state.Player1Id, state.Player2Id, battle,
            owner: null, services, state.PacketCapacity);
        proxy.Restore(state, persist);

        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (games.ContainsKey(state.BattleId) || closed.Contains(state.BattleId))
                throw new InvalidOperationException("The battle ID is already registered.");

            var owner = SelectWorker(state.BattleId, workers.Values.Where(worker => !worker.Draining).ToArray());
            proxy.AssignRestoredOwner(owner.Dispatch);
            games.TryAdd(state.BattleId, proxy);
            return proxy;
        }
    }

    public void Relinquish(int battleId, GameProxy game)
    {
        game.Detach();
        games.TryRemove(new KeyValuePair<int, GameProxy>(battleId, game));
        closed.Remove(battleId);
    }

    public int AddWorker()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return CreateWorker();
        }
    }

    private int CreateWorker()
    {
        var id = nextWorkerId;
        nextWorkerId = checked(id + 1);
        workers.Add(id, new Worker(new BattleDispatchThread($"Battle worker {id}")));
        return id;
    }

    /// <summary>Retires an available worker. Returns false if it cannot be selected for retirement.</summary>
    public async Task<bool> RemoveWorkerAsync(int workerId)
    {
        await retirement.WaitAsync().ConfigureAwait(false);
        try
        {
            Worker worker;
            Worker[] targets;
            KeyValuePair<int, GameProxy>[] assigned;
            lock (lifecycle)
            {
                if (disposed || !workers.TryGetValue(workerId, out worker!) || workers.Count == 1)
                    return false;

                worker.Draining = true;
                targets = workers.Values.Where(candidate => !candidate.Draining).ToArray();
                assigned = games.ToArray();
            }

            var transfers = assigned.Select(game =>
                game.Value.VacateAsync(worker.Dispatch, SelectWorker(game.Key, targets).Dispatch));
            await Task.WhenAll(transfers).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            worker.Dispatch.Dispose();
            lock (lifecycle)
                workers.Remove(workerId);
            return true;
        }
        finally
        {
            retirement.Release();
        }
    }

    public BattleWorkerState? GetWorkerState(int workerId)
    {
        lock (lifecycle)
        {
            if (workers.TryGetValue(workerId, out var worker))
                return StateOf(worker);
            return (uint)workerId < (uint)nextWorkerId ? BattleWorkerState.Stopped : null;
        }
    }

    public IReadOnlyList<BattleWorkerLoad> GetWorkerLoads()
    {
        lock (lifecycle)
        {
            var byOwner = games.Values.Select(game => game.ReadLoad()).ToLookup(game => game.Owner);
            return workers.Select(entry =>
            {
                var worker = entry.Value;
                var assigned = byOwner[worker.Dispatch];
                return new BattleWorkerLoad(entry.Key, StateOf(worker), assigned.Count(),
                    assigned.Count(game => game.Ready), assigned.Count(game => game.Waiting), worker.Dispatch.QueueLength);
            }).ToArray();
        }
    }

    private BattleWorkerState StateOf(Worker worker) =>
        disposed || worker.Draining ? BattleWorkerState.Draining : BattleWorkerState.Available;

    private static Worker SelectWorker(int battleId, Worker[] available) =>
        available[(int)((uint)battleId % (uint)available.Length)];

    private Task<bool> MoveBattleAsync(GameProxy game, int workerIndex)
    {
        lock (lifecycle)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)workerIndex, (uint)nextWorkerId, nameof(workerIndex));
            if (disposed || !workers.TryGetValue(workerIndex, out var target) || target.Draining)
                return Task.FromResult(false);
            return game.MoveToAsync(target.Dispatch);
        }
    }

    private void RememberClosed(int battleId, BattleReceipts receipts)
    {
        closed.Add(battleId, receipts);
        games.TryRemove(battleId, out _);
    }

    public void Dispose()
    {
        KeyValuePair<int, GameProxy>[] active;
        lock (lifecycle)
        {
            if (disposed)
                return;

            disposed = true;
            active = games.ToArray();
        }

        var pending = active.Select(game => DisposeBattleAsync(game.Key, game.Value));
        Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        retirement.Wait();
        try
        {
            if (Router.IsValueCreated)
                Router.Value.Dispose();
            foreach (var worker in workers.Values)
                worker.Dispatch.Dispose();
            lock (lifecycle)
                workers.Clear();
        }
        finally
        {
            retirement.Release();
        }
    }

    private async Task DisposeBattleAsync(int id, GameProxy game)
    {
        if (game.SavesProgress)
        {
            // The durable host normally checkpoints and detaches first. If it is being
            // disposed after a failed startup, leave recovery to the last disk record.
            await game.FreezeAsync().ConfigureAwait(false);
            Relinquish(id, game);
        }
        else
            await game.StopAsync().ConfigureAwait(false);
    }

    private sealed record Worker(BattleDispatchThread Dispatch)
    {
        public bool Draining
        {
            get => Dispatch.Draining;
            set => Dispatch.Draining = value;
        }
    }
}
