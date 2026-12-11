using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SpaceBattle.Core;
using SpaceBattle.Server;
using static SpaceBattle.UnitTests.ServerQueueTests;

namespace SpaceBattle.UnitTests;

public sealed class ServerLifecycleTests
{
    [Fact]
    public async Task GameQueueRejectsOversizedPacketsAndPreservesAcceptedOrder()
    {
        using var server = new BattleServer(gameQueueCapacity: 2);
        server.AddGame(1, NewGame(), 1, 2);
        var output = Channel.CreateUnbounded<IServerMessage>();
        Assert.True(await server.Connect(1, 1, output.Writer));
        await ReadSnapshot(output);

        var move = BattleOrder.Move(1, 10);
        Assert.Equal("tooManyOrders", (await server.Receive(Packet(1, 1, 0, move, move, move))).Reason);
        Assert.Equal("accepted", (await server.Receive(Packet(1, 1, 0, move, BattleOrder.RotateClockwise(1, 10)))).Status);
        var second = Packet(1, 2, 0, BattleOrder.Move(2, 20));
        Assert.Equal("roundQueueFull", (await server.Receive(second)).Reason);
        Assert.Equal("accepted", (await server.Receive(second with { Orders = [] })).Status);

        var ship = (await ReadSnapshot(output)).Snapshot.Ships[0];
        Assert.Equal(new Vector2D(2, 1), ship.Position);
        Assert.NotEqual(0, ship.Direction);
    }

    [Fact]
    public void TimeBudgetEndsQuantumAfterTheRunningCommand()
    {
        var queue = new GameCommandQueue();
        var executed = new List<int>();
        queue.Enqueue(new ActionCommand(() => executed.Add(1)));
        queue.Enqueue(new ActionCommand(() => executed.Add(2)));

        Assert.True(queue.ExecuteQuantum(2, TimeSpan.Zero));
        Assert.Equal([1], executed);
        Assert.False(queue.ExecuteQuantum(2, TimeSpan.FromSeconds(1)));
        Assert.Equal([1, 2], executed);
    }

    [Fact]
    public async Task MigrationPausesAdmissionThenContinuesOnANewWorkerWithTheSameBattle()
    {
        using var server = new BattleServer(commandQuantum: 1);
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var threads = new ConcurrentQueue<int>();
        const string rule = "Collisions.Ship.TrackWorker";
        var config = NewGame(fuelCost: 2) with
        {
            InitialShips = [new(10, 1, new(1, 1), 0, 10), new(20, 2, new(1, 1), 0, 10)],
            ShipCollisionRuleKey = rule,
            CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
            {
                [rule] = _ => new ActionCommand(() =>
                {
                    threads.Enqueue(Environment.CurrentManagedThreadId);
                    if (entered.TrySetResult())
                        Assert.True(unblock.Wait(ServerQueueTests.Timeout));
                })
            }
        };
        server.AddGame(1, config, 1, 2);
        var output = Channel.CreateUnbounded<IServerMessage>();
        Assert.True(await server.Connect(1, 1, output.Writer));
        await ReadSnapshot(output);
        await server.MigrateGameAsync(1, 0);
        await server.Receive(Packet(1, 1, 0));
        await server.Receive(Packet(1, 2, 0));
        var afterMove = Packet(1, 1, 1);

        try
        {
            await entered.Task.WaitAsync(ServerQueueTests.Timeout);
            var migration = server.MigrateGameAsync(1, 1);
            Assert.False(migration.IsCompleted);
            Assert.Equal("retryLater", (await server.Receive(afterMove)).Status);
            Assert.False(await server.Connect(1, 2, Channel.CreateUnbounded<IServerMessage>().Writer));
            unblock.Set();

            await migration.WaitAsync(ServerQueueTests.Timeout);
            Assert.Equal(1, (await ReadSnapshot(output)).Step);
            Assert.Equal("accepted", (await server.Receive(afterMove)).Status);
            Assert.Equal("accepted", (await server.Receive(Packet(1, 2, 1))).Status);
            Assert.Equal(2, (await ReadSnapshot(output)).Step);
            Assert.Equal(2, threads.Distinct().Count());

            var move = Packet(1, 1, 2, BattleOrder.Move(1, 10));
            Assert.Equal("accepted", (await server.Receive(move)).Status);
            await server.MigrateGameAsync(1, 0).WaitAsync(ServerQueueTests.Timeout);
            Assert.Equal("accepted", (await server.Receive(move)).Status);
            Assert.Equal("accepted", (await server.Receive(Packet(1, 2, 2))).Status);
            var ship = (await ReadSnapshot(output)).Snapshot.Ships[0];
            Assert.Equal(new Vector2D(2, 1), ship.Position);
            Assert.Equal(8, ship.Fuel);
        }
        finally
        {
            unblock.Set();
        }
    }

    [Fact]
    public async Task BoundaryRequestsWaitForTheReadyQueueToFinish()
    {
        using var worker = new ServerThread(commandQuantum: 1, inboxCapacity: 8);
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var battle = new Battle(NewGame());
        battle.EventRecorded += battleEvent =>
        {
            if (battleEvent.Kind == BattleEventKind.OrderReceived && entered.TrySetResult())
                Assert.True(unblock.Wait(ServerQueueTests.Timeout));
        };
        var game = new GameReceiver(1, battle, 1, 2);

        try
        {
            await worker.Invoke(() =>
            {
                var move = BattleOrder.Move(1, 10);
                game.Receive(Packet(1, 1, 0, move, move, move, move), worker);
                return game.Receive(Packet(1, 2, 0), worker);
            }, null!);
            await entered.Task.WaitAsync(ServerQueueTests.Timeout);

            var first = worker.WaitForBoundaryAsync(game);
            var second = worker.WaitForBoundaryAsync(game);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            unblock.Set();

            await Task.WhenAll(first, second).WaitAsync(ServerQueueTests.Timeout);
            Assert.Equal(1, battle.Step);
            Assert.Equal(new Vector2D(5, 1), battle.GetSnapshot().Ships[0].Position);
        }
        finally
        {
            unblock.Set();
        }
    }

    [Fact]
    public async Task StoppingRejectsNewAssignmentsAndMigrationValidatesTheDestination()
    {
        var server = new BattleServer();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("workerIndex", () => server.MigrateGameAsync(1, -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("workerIndex", () => server.MigrateGameAsync(1, 2));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => server.MigrateGameAsync(2, 0));
        server.Dispose();
        Assert.Throws<InvalidOperationException>(() => server.AddGame(1, NewGame(), 1, 2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.MigrateGameAsync(1, 0));
    }

    [Fact]
    public async Task StopDrainsReadyWorkAndRestoresExactMotionAndPendingPackets()
    {
        using var directory = new TestDirectory();
        var store = new SnapshotStore(directory.File);
        using var original = new BattleServer(commandQuantum: 1);
        var template = NewGame(fuelCost: 2);
        var game = template with
        {
            InitialShips = [template.InitialShips[0] with { Speed = 1.45d, Direction = 0.3d, Position = new(4, 4) }, template.InitialShips[1]]
        };
        original.AddGame(1, game, 1, 2);
        original.AddGame(2, game, 1, 2);
        var ready = Packet(1, 1, 0, BattleOrder.RotateClockwise(1, 10), BattleOrder.Fire(1, 10));
        var incomplete = Packet(2, 1, 0, BattleOrder.Move(1, 10), BattleOrder.Move(1, 10));
        Assert.Equal("accepted", (await original.Receive(ready)).Status);
        Assert.Equal("accepted", (await original.Receive(Packet(1, 2, 0))).Status);
        Assert.Equal("accepted", (await original.Receive(incomplete)).Status);
        await original.StopAndSaveAsync(store).WaitAsync(ServerQueueTests.Timeout);

        var state = Assert.IsType<GameCheckpoint[]>(await store.LoadAsync());
        var firstState = state.Single(item => item.GameId == 1).Battle;
        Assert.Equal(1, firstState.State.Step);
        Assert.Single(firstState.State.Meteorites);
        Assert.Single(firstState.State.Rockets);
        Assert.Equal(1.45d, firstState.Motion[0].Speed);
        Assert.Equal(0.3d, firstState.Motion[0].BaseDirection);
        Assert.NotEqual(0, firstState.Motion[0].DirectionStep);

        using var restored = new BattleServer(gameQueueCapacity: 1);
        restored.Restore(state);
        var first = Channel.CreateUnbounded<IServerMessage>();
        var second = Channel.CreateUnbounded<IServerMessage>();
        Assert.True(await restored.Connect(1, 1, first.Writer));
        Assert.True(await restored.Connect(2, 1, second.Writer));

        var resumed = (await ReadSnapshot(first)).Snapshot;
        Assert.Equal(firstState.State.Ships, resumed.Ships);
        Assert.Equal(firstState.State.Rockets, resumed.Rockets);
        Assert.Equal(firstState.State.Meteorites, resumed.Meteorites);
        Assert.Equal(0, (await ReadSnapshot(second)).Step);

        Assert.Equal("accepted", (await restored.Receive(ready)).Status);
        Assert.Equal("accepted", (await restored.Receive(incomplete)).Status);
        Assert.Equal("accepted", (await restored.Receive(Packet(2, 2, 0))).Status);
        var completed = (await ReadSnapshot(second)).Snapshot;
        Assert.Equal(1, completed.Step);
        Assert.Equal(new Vector2D(6, 4), completed.Ships[0].Position);
        Assert.Equal(6, completed.Ships[0].Fuel);

        await restored.Receive(Packet(1, 1, 1, BattleOrder.RotateCounterClockwise(1, 10)));
        await restored.Receive(Packet(1, 2, 1));
        Assert.Equal(0.3d, (await ReadSnapshot(first)).Snapshot.Ships[0].Direction, 12);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"version":2,"games":[]}""")]
    [InlineData("""{"version":1}""")]
    public async Task InvalidSnapshotFailsStartupWithoutReplacingTheFile(string contents)
    {
        using var directory = new TestDirectory();
        await File.WriteAllTextAsync(directory.File, contents);
        await using var app = Program.CreateApplication(Options(directory.File));
        await Assert.ThrowsAsync<InvalidDataException>(() => app.StartAsync());
        await app.StopAsync();
        Assert.Equal(contents, await File.ReadAllTextAsync(directory.File));
    }

    [Fact]
    public async Task UnsaveableBattleLeavesTheLastGoodSnapshotIntact()
    {
        using var directory = new TestDirectory();
        var store = new SnapshotStore(directory.File);
        await store.SaveAsync([]);
        var previous = await File.ReadAllTextAsync(directory.File);
        var server = new BattleServer();
        server.AddGame(1, NewGame() with { CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>() }, 1, 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.StopAndSaveAsync(store));
        Assert.Equal(previous, await File.ReadAllTextAsync(directory.File));
    }

    [Fact]
    public async Task WorkerFailurePreventsSavingAPartiallyExecutedRound()
    {
        using var directory = new TestDirectory();
        var store = new SnapshotStore(directory.File);
        const string rule = "Collisions.Ship.Fail";
        var config = NewGame() with
        {
            InitialShips = [new(10, 1, new(1, 1), 0, 10), new(20, 2, new(1, 1), 0, 10)],
            ShipCollisionRuleKey = rule,
            CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
            {
                [rule] = _ => new ActionCommand(() => throw new InvalidOperationException("test failure"))
            }
        };
        var server = new BattleServer();
        server.AddGame(1, config, 1, 2);
        await server.Receive(Packet(1, 1, 0));
        await server.Receive(Packet(1, 2, 0));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StopAndSaveAsync(store));
        Assert.Equal("test failure", error.InnerException?.Message);
        Assert.False(File.Exists(directory.File));
    }

    [Fact]
    public async Task ConfiguredHostRestartsOnTheSavedStepAndReusesAcceptedReceipt()
    {
        using var directory = new TestDirectory();
        using var timeout = new CancellationTokenSource(ServerQueueTests.Timeout);
        var token = timeout.Token;
        var options = Options(directory.File);
        var id = Guid.NewGuid();
        var order = $$"""{"type":"orders","gameId":1,"replyToStep":0,"messageId":"{{id}}","orders":[{"kind":"Move","shipId":10}]}""";

        await using (var app = Program.CreateApplication(options))
        {
            await app.StartAsync(token);
            using var http = new HttpClient();
            var health = await http.GetAsync(new Uri(app.Urls.Single() + "/health"), token);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            await RejectSocket(app.Urls.Single(), null, token);
            await RejectSocket(app.Urls.Single(), "Basic first", token);
            await RejectSocket(app.Urls.Single(), "Bearer", token);
            await RejectSocket(app.Urls.Single(), "Bearer invalid", token);
            using var first = await Connect(app.Urls.Single(), "first", token);
            using var second = await Connect(app.Urls.Single(), "second", token);
            Assert.Equal(2, (await Read(first, token)).GetProperty("snapshot").GetProperty("ships")[0]
                .GetProperty("position").GetProperty("x").GetInt32());
            await Read(second, token);
            await Send(first, order, token);
            Assert.Equal("accepted", (await Read(first, token)).GetProperty("status").GetString());
            await Send(second, $$"""{"type":"orders","gameId":1,"replyToStep":0,"messageId":"{{Guid.NewGuid()}}","orders":[]}""", token);
            await Read(first, token);
            await app.StopAsync(token);
        }

        Assert.True(File.Exists(directory.File));
        await using var after = Program.CreateApplication(options);
        await after.StartAsync(token);
        using var resumed = await Connect(after.Urls.Single(), "first", token);
        var snapshot = await Read(resumed, token);
        Assert.Equal(1, snapshot.GetProperty("step").GetInt32());
        Assert.Equal(3, snapshot.GetProperty("snapshot").GetProperty("ships")[0].GetProperty("position").GetProperty("x").GetInt32());
        await Send(resumed, order, token);
        var receipt = await Read(resumed, token);
        Assert.Equal(id, receipt.GetProperty("messageId").GetGuid());
        Assert.Equal("accepted", receipt.GetProperty("status").GetString());
        await after.StopAsync(token);
    }

    [Fact]
    public async Task MainRejectsAnInvalidWorkerConfiguration()
    {
        using var directory = new TestDirectory();
        var arguments = Options(directory.File).Append("--SpaceBattle:WorkerCount=0").ToArray();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("workerCount", () => Program.Main(arguments));
    }

    private static string[] Options(string path) =>
        ["--SpaceBattle:Url=http://127.0.0.1:0", "--SpaceBattle:SnapshotPath=" + path,
            "--SpaceBattle:AgentTokens:1=first", "--SpaceBattle:AgentTokens:2=second",
            "--Logging:LogLevel:Default=Warning"];

    private static async Task<GameSnapshot> ReadSnapshot(Channel<IServerMessage> output) =>
        Assert.IsType<GameSnapshot>(await output.Reader.ReadAsync().AsTask().WaitAsync(ServerQueueTests.Timeout));

    private static Uri Address(string address) =>
        new UriBuilder(address) { Scheme = "ws", Path = "/ws", Query = "gameId=1" }.Uri;

    private static async Task<ClientWebSocket> Connect(string address, string secret, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + secret);
        await socket.ConnectAsync(Address(address), token);
        return socket;
    }

    private static async Task RejectSocket(string address, string? auth, CancellationToken token)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        if (auth is not null)
            socket.Options.SetRequestHeader("Authorization", auth);

        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(Address(address), token));
        Assert.Equal(HttpStatusCode.Unauthorized, socket.HttpStatusCode);
    }

    private static Task Send(ClientWebSocket socket, string message, CancellationToken token) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, true, token).AsTask();

    private static async Task<JsonElement> Read(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        var message = await socket.ReceiveAsync(buffer.AsMemory(), token);
        Assert.True(message.EndOfMessage);
        using var json = JsonDocument.Parse(buffer.AsMemory(0, message.Count));
        return json.RootElement.Clone();
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("spacebattle-lifecycle-");
        internal string File => Path.Combine(directory.FullName, "nested", "state.json");

        public TestDirectory() => Directory.CreateDirectory(Path.GetDirectoryName(File)!);

        public void Dispose() => directory.Delete(recursive: true);
    }
}
