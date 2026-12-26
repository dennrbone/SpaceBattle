using System.Collections.Concurrent;
using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

public sealed class BattleServer : IDisposable
{
    private readonly ServerThread[] workers;
    private readonly Dispatcher dispatcher;
    private readonly int gameQueueCapacity;
    private readonly ConcurrentDictionary<(SpaceBattleServer Lobby, int BattleId), byte> activeMatches = new();

    public BattleServer(int workerCount = 2, int commandQuantum = 8, int inboxCapacity = 1024,
        int gameQueueCapacity = 128, int quantumMilliseconds = 10)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commandQuantum);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inboxCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gameQueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantumMilliseconds);

        this.gameQueueCapacity = gameQueueCapacity;
        workers = new ServerThread[workerCount];
        for (var index = 0; index < workers.Length; index++)
            workers[index] = new ServerThread(commandQuantum, inboxCapacity, quantumMilliseconds);

        dispatcher = new Dispatcher(workers);
    }

    public void AddGame(int gameId, BattleConfig config, int firstPlayerId, int secondPlayerId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gameId);
        if (firstPlayerId == secondPlayerId)
            throw new ArgumentException("A battle requires two distinct players.", nameof(secondPlayerId));

        dispatcher.Register(gameId, new GameReceiver(gameId, new Battle(config), firstPlayerId, secondPlayerId, gameQueueCapacity));
    }

    public async Task<BattleResultRecord> RunMatchedBattleAsync(SpaceBattleServer lobby, int battleId, int maxTurns = 100,
        TimeSpan turnInterval = default)
    {
        ArgumentNullException.ThrowIfNull(lobby);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTurns);
        ArgumentOutOfRangeException.ThrowIfLessThan(turnInterval, TimeSpan.Zero);

        var key = (lobby, battleId);
        if (!activeMatches.TryAdd(key, 0))
            throw new InvalidOperationException("This match is already scheduled.");

        try
        {
            var match = new ScheduledMatch(lobby, battleId, maxTurns, turnInterval, dispatcher.ScheduleMatch);
            if (!await dispatcher.ScheduleMatch(match))
                throw new InvalidOperationException("The selected worker's inbox is full. Retry scheduling the match.");

            return await match.Completion;
        }
        finally
        {
            activeMatches.TryRemove(key, out _);
        }
    }

    public Task MigrateGameAsync(int gameId, int workerIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(workerIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(workerIndex, workers.Length);
        return dispatcher.MoveAsync(gameId, workers[workerIndex]);
    }

    internal string? CheckAccess(int gameId, int playerId) => dispatcher.CheckAccess(gameId, playerId);

    internal Task<bool> Connect(int gameId, int playerId, ChannelWriter<IServerMessage> output) =>
        dispatcher.Connect(gameId, playerId, output);

    internal Task<OrdersReceipt> Receive(AgentOrders message) => dispatcher.Receive(message);

    internal void Restore(GameCheckpoint[] saved)
    {
        foreach (var checkpoint in saved)
            dispatcher.Register(checkpoint.GameId, GameReceiver.RestoreCheckpoint(checkpoint, gameQueueCapacity));
    }

    internal Task StopAndSaveAsync(SnapshotStore store) => dispatcher.StopAsync(store);

    public void Dispose() => dispatcher.StopAsync(null).GetAwaiter().GetResult();
}
