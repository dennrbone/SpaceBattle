using System.Collections.Concurrent;

namespace SpaceBattle.Core;

public sealed class BattleScheduler : IDisposable
{
    private readonly object lifecycle = new();
    private readonly ConcurrentDictionary<int, GameProxy> games = new();
    private readonly BattleDispatchThread router;
    private readonly BattleDispatchThread[] workers;
    private readonly IBattleSnapshotSink snapshots;
    private readonly int pendingPacketCapacity;
    private bool disposed;

    public BattleScheduler(int workerCount, IBattleSnapshotSink snapshots, int pendingPacketCapacity = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pendingPacketCapacity);
        ArgumentNullException.ThrowIfNull(snapshots);
        this.snapshots = snapshots;
        this.pendingPacketCapacity = pendingPacketCapacity;
        Receiver = new Receiver(games);
        router = new BattleDispatchThread("Battle router", game => game.Route());
        workers = new BattleDispatchThread[workerCount];
        for (var index = 0; index < workers.Length; index++)
            workers[index] = new BattleDispatchThread($"Battle worker {index}", game => game.RunQuantum());
    }

    public Receiver Receiver { get; }

    /// <summary>Transfers exclusive use of a prepared battle to the scheduler.</summary>
    public GameProxy StartBattle(int battleId, int player1Id, int player2Id, Battle battle, int? workerIndex = null)
    {
        ArgumentNullException.ThrowIfNull(battle);
        ArgumentOutOfRangeException.ThrowIfEqual(player1Id, player2Id);
        var owner = workerIndex ?? (int)((uint)battleId % (uint)workers.Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)owner, (uint)workers.Length, nameof(workerIndex));
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (games.ContainsKey(battleId))
                throw new InvalidOperationException("The battle ID is already registered.");

            battle.ClaimForScheduling();
            var proxy = new GameProxy(battleId, player1Id, player2Id, battle, owner, workers,
                router, snapshots, pendingPacketCapacity);
            games.TryAdd(battleId, proxy);
            proxy.Start();
            return proxy;
        }
    }

    public void Dispose()
    {
        Task[] pending;
        lock (lifecycle)
        {
            if (disposed)
                return;

            disposed = true;
            pending = games.Values.Select(game => (Task)game.StopAsync()).ToArray();
        }

        Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        router.Dispose();
        foreach (var worker in workers)
            worker.Dispose();
    }
}
