using System.Text.Json;
using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class GameStateTests
{
    [Fact]
    public void FullStateRecreatesRulesObjectsCountersAndFifoForTheNextTick()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 60,
            Height = 50,
            ShipSpeed = 2,
            RocketSpeed = 3,
            MeteoriteSpeed = 1,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(3, 10), 0), new(new(3, 11), 0)],
            MovementFuelCost = 2,
            MovementJson = """["Commands.CheckFuel","Commands.Move","Commands.BurnFuel"]""",
            RuleConfigs = new Dictionary<string, string> { ["RotateClockwise"] = """["Commands.CheckFuel","Commands.RotateClockwise"]""" },
            RefuelEnabled = true,
            MaxFuelTransfer = 3,
            ShipCollisionBehavior = ShipCollisionBehavior.Bounce,
            InitialShips = [
                new(10, 1, new(5, 5), 0, 9, 3),
                new(11, 1, new(1, 1), 0, 9, IsTanker: true, Speed: 0),
                new(20, 2, new(55, 45), Math.PI, 3),
                new(21, 2, new(3, 10), 0, 3)
            ]
        });
        battle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        battle.AdvanceStep();
        battle.Submit(BattleOrder.RotateClockwise(1, 10));
        battle.Submit(BattleOrder.Refuel(1, 10, 11, 2));
        battle.Submit(BattleOrder.Move(1, 10));

        var saved = RoundTrip(GameState.Create(8, 1, 2, battle, 4));
        Assert.Single(saved.Battle.Rockets);
        Assert.Single(saved.Battle.Meteorites);
        Assert.False(saved.Battle.Ships.Single(ship => ship.Id == 21).IsActive);
        Assert.NotNull(saved.Battle.Ships.Single(ship => ship.Id == 10).PendingRocket);
        Assert.Equal(3, saved.Battle.NextObjectId);
        Assert.Equal(1, saved.Battle.MeteoriteSpawnIndex);
        Assert.Equal(new[] { "Orders.RotateClockwise", "Orders.Refuel", "Orders.Move" }, saved.Battle.Orders.Select(o => o.Key));
        var restored = saved.Restore(null);
        Assert.Equal(JsonSerializer.Serialize(saved.Battle, GameState.Json), JsonSerializer.Serialize(restored.Capture(), GameState.Json));
        for (var index = 0; index < 3; index++)
            Assert.Equal(battle.ProcessNextCommand(), restored.ProcessNextCommand());
        Assert.Equal(battle.AdvanceStep(), restored.AdvanceStep());
        Assert.Equal(JsonSerializer.Serialize(battle.Capture(), GameState.Json), JsonSerializer.Serialize(restored.Capture(), GameState.Json));
        Assert.Equal(new Vector2D(5, 3), restored.GetSnapshot().Ships.First().Position);
    }

    [Fact]
    public void MissingStrategyUnknownVersionAndInvalidCommandsDoNotRestore()
    {
        var key = "Collisions.Ship.Custom.v1";
        var catalog = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
        {
            [key] = _ => new ActionCommand(() => { })
        };
        var battle = new Battle(new BattleConfig { ShipCollisionRuleKey = key, CollisionStrategies = catalog });
        battle.Submit(BattleOrder.Move(1, 2));
        var saved = RoundTrip(GameState.Create(4, 1, 2, battle, 1));
        Assert.Throws<InvalidDataException>(() => saved.Validate());
        saved.Validate(catalog);
        Assert.Throws<InvalidDataException>(() => (saved with { Version = 999 }).Validate(catalog));
        Assert.Throws<InvalidDataException>(() => (saved with
        {
            Battle = saved.Battle with { Orders = [saved.Battle.Orders[0] with { Key = "Orders.Unknown" }] }
        }).Validate(catalog));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GameState>("{}", GameState.Json));
    }

    [Fact]
    public async Task FrozenDeadlineAndMailboxSurviveRestoreWithoutConsumingTimeOffline()
    {
        var sink = new SnapshotQueue();
        var clock = new FrozenClock();
        using var source = new BattleScheduler(1, sink, TimeSpan.FromSeconds(10), clock);
        var proxy = source.StartBattle(7, 1, 2, new Battle(10, 10));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sink.Messages.Reader.ReadAsync(timeout.Token);
        Assert.True(SpinWait.SpinUntil(() => source.GetWorkerLoads()[0].WaitingBattles == 1 && clock.LastDelay.HasValue,
            TimeSpan.FromSeconds(5)));
        clock.Elapsed = TimeSpan.FromSeconds(3);
        await proxy.FreezeAsync().WaitAsync(timeout.Token);
        var saved = RoundTrip(proxy.CaptureState());
        Assert.Equal(10, saved.Battle.Step);
        Assert.Equal(0, saved.OpenRequest!.Snapshot.Step);
        Assert.Equal(TimeSpan.FromSeconds(7), saved.WaitRemaining);

        var destinationClock = new FrozenClock();
        using var destination = new BattleScheduler(1, new SnapshotQueue(), TimeSpan.FromMinutes(1), destinationClock);
        var restored = destination.RestoreBattle(saved);
        restored.Resume();
        Assert.Equal(TimeSpan.FromSeconds(7), destinationClock.LastDelay);
        Assert.Equal(0, destination.Receiver.GetOpenRequest(7, 2)!.Snapshot.Step);
        await restored.FreezeAsync().WaitAsync(timeout.Token);
        var id = Guid.NewGuid();
        var receipt = await restored.ReceiveAtBoundaryAsync(1, 0, id, [BattleOrder.Move(1, 10)], _ => Task.CompletedTask);
        Assert.Equal(ReplyReceipt.Accepted, receipt.Receipt);
        var withPacket = RoundTrip(restored.CaptureState());
        Assert.Equal(id, Assert.Single(withPacket.Incoming).MessageId);
        Assert.Equal(TimeSpan.FromSeconds(7), withPacket.WaitRemaining);

        using var next = new BattleScheduler(1, new SnapshotQueue());
        var recovered = next.RestoreBattle(withPacket);
        Assert.Equal(ReplyReceipt.Accepted, next.Receiver.Receive(7, 1, 0, id, [BattleOrder.Move(1, 10)]));
        Assert.Equal(ReplyReceipt.MessageIdConflict, next.Receiver.Receive(7, 1, 0, id, []));
        Assert.Equal(0, recovered.CaptureState().OpenRequest!.Snapshot.Step);
        next.Relinquish(7, recovered);
        destination.Relinquish(7, restored);
    }

    [Fact]
    public async Task RestoredWorkerExecutesCoreQueueOnItsFirstQuantum()
    {
        var battle = new Battle(10, 10);
        battle.AddShip(10, 1, new(1, 1), new(1, 0), 0);
        battle.AddShip(20, 2, new(8, 8), new(1, 0), 0);
        battle.Submit(BattleOrder.Move(1, 10));
        var state = RoundTrip(GameState.Create(9, 1, 2, battle, 2));
        var sink = new SnapshotQueue();
        using var destination = new BattleScheduler(1, sink);
        var restored = destination.RestoreBattle(state);
        restored.Resume();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sink.Messages.Reader.ReadAsync(timeout.Token);
        Assert.True(SpinWait.SpinUntil(() => destination.GetWorkerLoads()[0].WaitingBattles == 1, TimeSpan.FromSeconds(5)));
        await restored.FreezeAsync().WaitAsync(timeout.Token);
        Assert.Empty(restored.CaptureState().Battle.Orders);
        Assert.Equal(new Vector2D(2, 1), restored.CaptureState().Battle.Ships[0].Position);
        destination.Relinquish(9, restored);
    }

    [Fact]
    public async Task FreezeWaitsForRunningQuantumWhileAnotherWorkerCanAdvance()
    {
        var battle = new Battle(new BattleConfig
        {
            ShipSpeed = 2,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(1, 1), 0)]
        });
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        battle.EventRecorded += entry =>
        {
            if (entry.Kind == BattleEventKind.MeteoriteSpawned && battle.Step == 1)
            {
                started.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        var sink = new SnapshotQueue();
        using var scheduler = new BattleScheduler(2, sink);
        var frozen = scheduler.StartBattle(19, 1, 2, battle, workerIndex: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            var freeze = frozen.FreezeAsync();
            Assert.False(freeze.IsCompleted);
            scheduler.StartBattle(20, 1, 2, new Battle(10, 10), workerIndex: 1);
            Assert.Equal(19, (await sink.Messages.Reader.ReadAsync(timeout.Token)).BattleId);
            Assert.Equal(20, (await sink.Messages.Reader.ReadAsync(timeout.Token)).BattleId);
            release.Set();
            await freeze.WaitAsync(timeout.Token);
            var state = RoundTrip(frozen.CaptureState());
            Assert.Equal(1, state.Battle.Step);
            Assert.Equal(9, state.Cycle.RemainingTicks);
            Assert.Single(state.Battle.Meteorites);
            state.Validate();
            frozen.Resume();
        }
        finally
        {
            release.Set();
        }
    }

    private static GameState RoundTrip(GameState state) =>
        JsonSerializer.Deserialize<GameState>(JsonSerializer.SerializeToUtf8Bytes(state, GameState.Json), GameState.Json)!;

    private sealed class SnapshotQueue : IBattleSnapshotSink
    {
        public Channel<BattleSnapshotRequest> Messages { get; } = Channel.CreateUnbounded<BattleSnapshotRequest>();

        public void Enqueue(BattleSnapshotRequest request) => Messages.Writer.TryWrite(request);
    }

    private sealed class FrozenClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public TimeSpan? LastDelay { get; private set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            LastDelay = dueTime;
            return new Timer(_ => { });
        }
    }
}
