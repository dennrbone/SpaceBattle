using System.Collections.Concurrent;
using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

public sealed class BattleServer : IDisposable
{
    private readonly ServerThread[] workers;
    private readonly ConcurrentDictionary<int, Route> games = new();

    public BattleServer(int workerCount = 2, int commandQuantum = 8, int inboxCapacity = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commandQuantum);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inboxCapacity);

        workers = new ServerThread[workerCount];
        for (var index = 0; index < workers.Length; index++)
            workers[index] = new ServerThread(commandQuantum, inboxCapacity);
    }

    public void AddGame(int gameId, BattleConfig config, int firstPlayerId, int secondPlayerId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gameId);
        if (firstPlayerId == secondPlayerId)
            throw new ArgumentException("A battle requires two distinct players.", nameof(secondPlayerId));

        var game = new GameReceiver(gameId, new Battle(config), firstPlayerId, secondPlayerId);
        if (!games.TryAdd(gameId, new Route(game, workers[(gameId - 1) % workers.Length])))
            throw new ArgumentException("This game is already registered.", nameof(gameId));
    }

    internal string? CheckAccess(int gameId, int playerId)
    {
        if (!games.TryGetValue(gameId, out var route))
            return "unknownGame";

        return route.Game.Includes(playerId) ? null : "notParticipant";
    }

    internal Task<bool> Connect(int gameId, int playerId, ChannelWriter<IServerMessage> output)
    {
        var route = games[gameId];
        return route.Worker.Invoke(() => route.Game.Connect(playerId, output), unavailable: false);
    }

    internal Task<OrdersReceipt> Receive(AgentOrders message)
    {
        if (CheckAccess(message.GameId, message.PlayerId) is { } reason)
            return Task.FromResult(OrdersReceipt.Rejected(message, reason));

        var route = games[message.GameId];
        return route.Worker.Invoke(() => route.Game.Receive(message, route.Worker), OrdersReceipt.RetryLater(message));
    }

    public void Dispose()
    {
        foreach (var worker in workers)
            worker.Dispose();

        foreach (var route in games.Values)
            route.Game.DisconnectAll();
    }

    private sealed record Route(GameReceiver Game, ServerThread Worker);
}
