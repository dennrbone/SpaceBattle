using System.Collections.Concurrent;
using System.Threading.Channels;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class ServerQueueTests
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ServerValidatesCurrentStepAndCopiesAcceptedReceiptAcrossSteps()
    {
        using var server = new BattleServer(commandQuantum: 1);
        server.AddGame(1, NewGame(), 1, 2);
        server.AddGame(2, NewGame(fuelCost: 2), 1, 2);
        var gameOne = Channel.CreateUnbounded<IServerMessage>();
        var gameTwo = Channel.CreateUnbounded<IServerMessage>();
        Assert.True(await server.Connect(1, 1, gameOne.Writer));
        Assert.True(await server.Connect(2, 1, gameTwo.Writer));
        Assert.Equal(0, (await Snapshot(gameOne)).Step);
        Assert.Equal(0, (await Snapshot(gameTwo)).Step);

        var order = BattleOrder.Move(1, 10);
        var first = Packet(1, 1, 0, order);
        Assert.Equal("unknownGame", (await server.Receive(first with { GameId = 3 })).Reason);
        Assert.Equal("notParticipant", (await server.Receive(first with { PlayerId = 5 })).Reason);
        Assert.Equal("futureReply", (await server.Receive(first with { ReplyToStep = 1 })).Reason);
        var accepted = await server.Receive(first);
        Assert.Equal("accepted", accepted.Status);
        Assert.False(gameOne.Reader.TryRead(out _));
        Assert.Equal("alreadySubmitted", (await server.Receive(Packet(1, 1, 0))).Reason);
        Assert.Equal("messageIdConflict", (await server.Receive(first with { Orders = [] })).Reason);
        Assert.Equal("messageIdConflict", (await server.Receive(first with { ReplyToStep = 1 })).Reason);

        // A battle waiting for its second agent does not prevent other battles from advancing.
        Assert.Equal("accepted", (await server.Receive(Packet(2, 1, 0, order))).Status);
        Assert.Equal("accepted", (await server.Receive(Packet(2, 2, 0))).Status);
        var second = await Snapshot(gameTwo);
        Assert.Equal(1, second.Step);
        Assert.Equal(8, second.Snapshot.Ships[0].Fuel);
        Assert.False(gameOne.Reader.TryRead(out _));

        Assert.Equal("accepted", (await server.Receive(Packet(1, 2, 0))).Status);
        var snapshot = await Snapshot(gameOne);
        Assert.Equal(1, snapshot.Step);
        Assert.Equal(new Vector2D(2, 1), snapshot.Snapshot.Ships[0].Position);
        Assert.Equal(10, snapshot.Snapshot.Ships[0].Fuel);
        Assert.Single(snapshot.Snapshot.Meteorites);

        Assert.Equal(accepted, await server.Receive(first with { Orders = [order] }));
        var stale = await server.Receive(Packet(1, 1, 0));
        Assert.Equal("staleReply", stale.Reason);
        Assert.Equal(1, stale.ExpectedReplyToStep);
        Assert.Equal("accepted", (await server.Receive(Packet(1, 1, 1))).Status);
        Assert.Equal("accepted", (await server.Receive(Packet(1, 2, 1))).Status);
        var next = await Snapshot(gameOne);
        Assert.Equal(2, next.Step);
        Assert.Equal(snapshot.Snapshot.Ships[0].Position, next.Snapshot.Ships[0].Position);
        Assert.NotEqual(snapshot.Snapshot.Meteorites[0].Position, next.Snapshot.Meteorites[0].Position);
    }

    [Fact]
    public async Task WorkerAlternatesInboxWithFifoCommandQuantaForReadyGames()
    {
        using var worker = new ServerThread(commandQuantum: 2, inboxCapacity: 8, quantumMilliseconds: 10_000);
        var events = new ConcurrentQueue<string>();
        var first = new Battle(NewGame());
        var second = new Battle(NewGame());
        var gameOne = new GameReceiver(1, first, 1, 2);
        var gameTwo = new GameReceiver(2, second, 1, 2);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? input = null;
        var firstCount = 0;

        first.EventRecorded += battleEvent =>
        {
            if (battleEvent.Kind != BattleEventKind.OrderReceived)
                return;

            events.Enqueue("A");
            if (++firstCount == 1)
            {
                input = worker.Invoke(() =>
                {
                    events.Enqueue("inbox");
                    return true;
                }, false);
            }
        };
        second.EventRecorded += battleEvent =>
        {
            if (battleEvent.Kind == BattleEventKind.OrderReceived)
                events.Enqueue("B");
            if (battleEvent.Kind == BattleEventKind.MeteoriteSpawned)
                completed.TrySetResult();
        };

        Assert.True(await worker.Invoke(() =>
        {
            var a = BattleOrder.Move(1, 10);
            var b = BattleOrder.Move(2, 20);
            gameOne.Receive(Packet(1, 1, 0, a, a, a), worker);
            gameOne.Receive(Packet(1, 2, 0, b), worker);
            gameTwo.Receive(Packet(2, 1, 0, a, a, a), worker);
            gameTwo.Receive(Packet(2, 2, 0, b), worker);
            return true;
        }, false));

        await completed.Task.WaitAsync(Timeout);
        Assert.True(await input!);
        Assert.Equal(["A", "A", "inbox", "B", "B", "A", "A", "B", "B"], events);
    }

    [Fact]
    public async Task WorkerBackpressureDoesNotBlockOrDropAlreadyQueuedWork()
    {
        using var worker = new ServerThread(1, 1);
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = worker.Invoke(() =>
        {
            entered.SetResult();
            return unblock.Wait(Timeout);
        }, false);
        try
        {
            await entered.Task.WaitAsync(Timeout);
            var queued = worker.Invoke<int>(() => 7, -1);
            Assert.Equal(-1, await worker.Invoke<int>(() => 8, -1));
            Assert.False(queued.IsCompleted);
            unblock.Set();
            Assert.True(await running);
            Assert.Equal(7, await queued);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => worker.Invoke<bool>(() => throw new InvalidOperationException(), false));
            Assert.True(await worker.Invoke(() => true, false));
        }
        finally
        {
            unblock.Set();
        }
    }

    [Fact]
    public async Task BusyWorkerReturnsRetryLaterWithoutDelayingAnotherWorker()
    {
        using var server = new BattleServer(workerCount: 2, commandQuantum: 1, inboxCapacity: 1);
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string rule = "Collisions.Ship.WaitForTest";
        server.AddGame(1, new BattleConfig
        {
            InitialShips = [new(10, 1, new(1, 1), 0, 10), new(20, 2, new(1, 1), 0, 10)],
            ShipCollisionRuleKey = rule,
            CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
            {
                [rule] = _ => new ActionCommand(() =>
                {
                    entered.TrySetResult();
                    Assert.True(unblock.Wait(Timeout));
                })
            }
        }, 1, 2);
        server.AddGame(2, NewGame(), 1, 2);
        var other = Channel.CreateUnbounded<IServerMessage>();
        Assert.True(await server.Connect(2, 1, other.Writer));
        await Snapshot(other);

        await server.Receive(Packet(1, 1, 0));
        await server.Receive(Packet(1, 2, 0));
        try
        {
            await entered.Task.WaitAsync(Timeout);
            var queued = server.Receive(Packet(1, 1, 1));
            var retry = Packet(1, 2, 1);
            Assert.Equal("retryLater", (await server.Receive(retry)).Status);
            Assert.False(queued.IsCompleted);

            Assert.Equal("accepted", (await server.Receive(Packet(2, 1, 0))).Status);
            Assert.Equal("accepted", (await server.Receive(Packet(2, 2, 0))).Status);
            Assert.Equal(1, (await Snapshot(other)).Step);
            unblock.Set();

            Assert.Equal("accepted", (await queued).Status);
            Assert.Equal("accepted", (await server.Receive(retry)).Status);
        }
        finally
        {
            unblock.Set();
        }
    }

    [Fact]
    public async Task WorkerReturnsRetryLaterWhenServerStopsAndDisconnectsSubscribers()
    {
        var server = new BattleServer();
        server.AddGame(1, NewGame(), 1, 2);
        var output = Channel.CreateUnbounded<IServerMessage>();
        Assert.True(await server.Connect(1, 1, output.Writer));
        await Snapshot(output);
        server.Dispose();

        Assert.Equal("retryLater", (await server.Receive(Packet(1, 1, 0))).Status);
        await output.Reader.Completion.WaitAsync(Timeout);
        Assert.False(await server.Connect(1, 1, output.Writer));
    }

    [Fact]
    public async Task FinishedAndFaultedGamesDoNotTakeMoreCommands()
    {
        using var worker = new ServerThread(2, 16);
        var finishedBattle = new Battle(new BattleConfig
        {
            InitialShips = [new(10, 1, new(1, 1), 0, 10), new(20, 2, new(1, 1), 0, 10)]
        });
        var finished = new GameReceiver(1, finishedBattle, 1, 2);
        var normal = Channel.CreateUnbounded<IServerMessage>();
        var faultedBattle = new Battle(NewGame());
        var faulted = new GameReceiver(2, faultedBattle, 1, 2);
        var failed = Channel.CreateUnbounded<IServerMessage>();
        faultedBattle.EventRecorded += _ => throw new InvalidOperationException("Simulated game error");
        await worker.Invoke(() =>
        {
            finished.Connect(1, normal.Writer);
            faulted.Connect(1, failed.Writer);
            finished.Receive(Packet(1, 1, 0), worker);
            finished.Receive(Packet(1, 2, 0), worker);
            faulted.Receive(Packet(2, 1, 0, BattleOrder.Move(1, 10)), worker);
            faulted.Receive(Packet(2, 2, 0), worker);
            return true;
        }, false);

        await Snapshot(normal);
        Assert.Equal(BattleStatus.Draw, (await Snapshot(normal)).Snapshot.Status);
        await Snapshot(failed);
        await failed.Reader.Completion.WaitAsync(Timeout);
        Assert.Equal("gameFinished", (await worker.Invoke(() => finished.Receive(Packet(1, 1, 1), worker), null!)).Reason);
        Assert.Equal("gameUnavailable", (await worker.Invoke(() => faulted.Receive(Packet(2, 1, 1), worker), null!)).Reason);
        Assert.False(await worker.Invoke(() => faulted.Connect(1, failed.Writer), true));
    }

    [Fact]
    public async Task SlowSubscriberDoesNotBlockItsBattle()
    {
        using var server = new BattleServer();
        server.AddGame(1, NewGame(), 1, 2);
        var slow = Channel.CreateBounded<IServerMessage>(1);
        var active = Channel.CreateUnbounded<IServerMessage>();
        Assert.True(await server.Connect(1, 1, slow.Writer));
        Assert.True(await server.Connect(1, 2, active.Writer));
        await Snapshot(active);

        await server.Receive(Packet(1, 1, 0));
        await server.Receive(Packet(1, 2, 0));
        Assert.Equal(1, (await Snapshot(active)).Step);
        Assert.Equal(0, (await Snapshot(slow)).Step);
        await slow.Reader.Completion.WaitAsync(Timeout);
        Assert.False(await server.Connect(1, 1, slow.Writer));
    }

    [Fact]
    public void ServerRejectsInvalidWorkerOptionsAndDuplicateGames()
    {
        Assert.Throws<ArgumentOutOfRangeException>("workerCount", () => new BattleServer(workerCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>("commandQuantum", () => new BattleServer(commandQuantum: 0));
        Assert.Throws<ArgumentOutOfRangeException>("inboxCapacity", () => new BattleServer(inboxCapacity: 0));

        using var server = new BattleServer();
        Assert.Throws<ArgumentOutOfRangeException>("gameId", () => server.AddGame(0, NewGame(), 1, 2));
        Assert.Throws<ArgumentException>("secondPlayerId", () => server.AddGame(1, NewGame(), 1, 1));
        server.AddGame(1, NewGame(), 1, 2);
        Assert.Throws<ArgumentException>("gameId", () => server.AddGame(1, NewGame(), 1, 2));
    }

    internal static AgentOrders Packet(int game, int player, int step, params BattleOrder[] orders) =>
        new(game, player, step, Guid.NewGuid(), orders);

    internal static BattleConfig NewGame(int? fuelCost = null) => new()
    {
        Width = 30,
        Height = 30,
        MovementFuelCost = fuelCost,
        MeteoriteSpawnPeriod = 1,
        MeteoriteSpawns = [new(new(5, 5), 0)],
        InitialShips = [new(10, 1, new(1, 1), 0, 10, 2), new(20, 2, new(1, 10), 0, 10, 2)]
    };

    private static async Task<GameSnapshot> Snapshot(Channel<IServerMessage> output) =>
        Assert.IsType<GameSnapshot>(await output.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
}
