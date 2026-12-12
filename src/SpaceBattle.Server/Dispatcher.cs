using System.Threading.Channels;

namespace SpaceBattle.Server;

internal sealed class Dispatcher(ServerThread[] workers)
{
    private readonly object gate = new();
    private readonly SemaphoreSlim transitions = new(1, 1);
    private readonly Dictionary<int, Route> games = new();
    private Task? stop;

    internal void Register(int gameId, GameReceiver game)
    {
        lock (gate)
        {
            ThrowIfStopping();
            var worker = SelectWorker();
            if (!games.TryAdd(gameId, new Route(game, worker)))
                throw new ArgumentException("This game is already registered.", nameof(gameId));
        }
    }

    internal Task<bool> ScheduleMatch(IScheduledGame match)
    {
        lock (gate)
        {
            ThrowIfStopping();
            var worker = SelectWorker();
            return worker.Invoke(() =>
            {
                worker.Schedule(match);
                return true;
            }, unavailable: false);
        }
    }

    private ServerThread SelectWorker() => workers
        .OrderBy(item => item.PendingMessages)
        .ThenBy(item => games.Values.Count(route => route.Worker == item))
        .First();

    internal string? CheckAccess(int gameId, int playerId)
    {
        lock (gate)
            return CheckAccess(games.GetValueOrDefault(gameId), playerId);
    }

    internal Task<bool> Connect(int gameId, int playerId, ChannelWriter<IServerMessage> output)
    {
        lock (gate)
        {
            var route = games[gameId];
            if (stop is not null || route.Moving)
                return Task.FromResult(false);

            return route.Worker.Invoke(() => route.Game.Connect(playerId, output), unavailable: false);
        }
    }

    internal Task<OrdersReceipt> Receive(AgentOrders message)
    {
        lock (gate)
        {
            var route = games.GetValueOrDefault(message.GameId);
            if (CheckAccess(route, message.PlayerId) is { } reason)
                return Task.FromResult(OrdersReceipt.Rejected(message, reason));

            if (stop is not null || route!.Moving)
                return Task.FromResult(OrdersReceipt.RetryLater(message));

            var worker = route.Worker;
            return worker.Invoke(() => route.Game.Receive(message, worker), OrdersReceipt.RetryLater(message));
        }
    }

    internal async Task MoveAsync(int gameId, ServerThread target)
    {
        await transitions.WaitAsync();
        try
        {
            Route route;
            lock (gate)
            {
                ThrowIfStopping();
                route = games[gameId];
                if (route.Worker == target)
                    return;

                route.Moving = true;
            }

            try
            {
                // All admitted messages precede this barrier. An incomplete round stays with the same game.
                await route.Worker.WaitForBoundaryAsync(route.Game);
                lock (gate)
                    route.Worker = target;
            }
            finally
            {
                lock (gate)
                    route.Moving = false;
            }
        }
        finally
        {
            transitions.Release();
        }
    }

    internal Task StopAsync(SnapshotStore? store)
    {
        lock (gate)
            return stop ??= Task.Run(async () =>
            {
                await transitions.WaitAsync();
                try
                {
                    foreach (var worker in workers)
                        worker.Dispose();

                    foreach (var route in games.Values)
                        route.Game.DisconnectAll();

                    if (store is not null)
                        await store.SaveAsync(games.Values.Select(route => route.Game.CaptureCheckpoint()).ToArray());
                }
                finally
                {
                    transitions.Release();
                }
            });
    }

    private void ThrowIfStopping()
    {
        if (stop is not null)
            throw new InvalidOperationException("The battle server is stopping.");
    }

    private static string? CheckAccess(Route? route, int playerId)
    {
        if (route is null)
            return "unknownGame";

        return route.Game.Includes(playerId) ? null : "notParticipant";
    }

    private sealed class Route(GameReceiver game, ServerThread worker)
    {
        internal GameReceiver Game { get; } = game;
        internal ServerThread Worker { get; set; } = worker;
        internal bool Moving { get; set; }
    }
}
