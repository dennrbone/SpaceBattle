using System.Collections.Concurrent;
using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed partial class BattleSchedulerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task QuantaKeepTheirScopeAndSharedRegistrationsAcrossUpdatesAndWorkerTransfer()
    {
        var parent = new BattleScopeParent();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var observed = new ConcurrentQueue<(string Battle, string? Worker, int Before, int After)>();
        parent.Update([
            .. Dependencies(1),
            new("Commands.Probe", "1", (scope, _) => new ActionCommand(() =>
            {
                var active = scope.Resolve<BattleScope>("Scopes.Current");
                Assert.Same(scope, active);
                var battle = active.Resolve<string>("BattleName");
                var before = active.Resolve<int>("Probe.Before");
                if (battle == "first" && before == 1)
                {
                    entered.TrySetResult();
                    Assert.True(release.Wait(Timeout));
                }
                observed.Enqueue((battle, Thread.CurrentThread.Name, before, active.Resolve<int>("Probe.After")));
            })),
            new("RuleOperations.Movement.Commands.Probe", "1", (_, _) => true)
        ]);
        var config = new BattleConfig
        {
            Width = 100,
            MovementJson = """["Commands.Probe", "Commands.Move"]""",
            InitialShips = [new(10, 1, new(1, 1), 0, 0), new(20, 2, new(1, 8), 0, 0)]
        };
        Battle Create(string name) => new(config, scope => scope.Register("BattleName", (_, _) => name), parent);

        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink, scopeParent: parent);
        var first = Create("first");
        var game = scheduler.StartBattle(1, 1, 2, first, workerIndex: 0);
        scheduler.StartBattle(2, 1, 2, Create("second"), workerIndex: 1);
        var firstRequest = await sink.Next(1);
        var secondRequest = await sink.Next(2);
        Assert.NotSame(first.Scope.Resolve<ICommand>("Commands.Probe"), first.Scope.Resolve<ICommand>("Commands.Probe"));
        int updated;
        try
        {
            Reply(1, firstRequest);
            await entered.Task.WaitAsync(Timeout);
            await Task.WhenAll(
                Task.Run(() => parent.Update([.. Dependencies(2), new("Probe.Writer2", "1", (_, _) => 2)])),
                Task.Run(() => parent.Update([.. Dependencies(3), new("Probe.Writer3", "1", (_, _) => 3)]))).WaitAsync(Timeout);
            var current = new Battle(parent, new BattleConfig()).Scope;
            updated = current.Resolve<int>("Probe.Before");
            Assert.Equal(2, current.Resolve<int>("Probe.Writer2"));
            Assert.Equal(3, current.Resolve<int>("Probe.Writer3"));
            Reply(2, secondRequest);
            var secondResult = (await sink.Next(2)).Snapshot;
            Assert.Equal(new Vector2D(1 + updated, 1), secondResult.Ships[0].Position);
            Assert.Contains(("second", "Battle worker 1", updated, updated), observed);
        }
        finally
        {
            release.Set();
        }

        var firstResult = await sink.Next(1);
        Assert.Equal(new Vector2D(2, 1), firstResult.Snapshot.Ships[0].Position);
        Assert.True(await game.MoveToAsync(1).WaitAsync(Timeout));
        Reply(1, firstResult);
        var resultAfterMove = (await sink.Next(1)).Snapshot;
        Assert.Equal(new Vector2D(2 + updated, 1), resultAfterMove.Ships[0].Position);
        Assert.Equal(new (string, string?, int, int)[]
        {
            ("second", "Battle worker 1", updated, updated),
            ("first", "Battle worker 0", 1, 1),
            ("first", "Battle worker 1", updated, updated)
        }, observed.ToArray());

        void Reply(int id, BattleSnapshotRequest request)
        {
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, id, 1, request.Snapshot.Step, BattleOrder.Move(1, 10)));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, id, 2, request.Snapshot.Step));
        }

        static ScopeRegistration[] Dependencies(int value) =>
        [
            new("Probe.Before", value.ToString(), (_, _) => value),
            new("Probe.After", value.ToString(), (_, _) => value),
            new("IMovingObject.Velocity", value.ToString(), (_, _) => new Vector2D(value, 0))
        ];
    }

    [Fact]
    public async Task Snapshot100PausesAt110AndResumesOnTheOpenReply()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(1, sink);
        var battle = CreateBattle(startAt: 100);
        var firstTick = new TickGate(battle, 101);
        var tenthTick = new TickGate(battle, 110);
        var fired = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.RocketFired)
                fired.SetResult(battle.Step);
        };
        var game = scheduler.StartBattle(1, 1, 2, battle);
        var initial = await sink.Next(1);
        Assert.Equal((1, 1, 2, 100), (initial.BattleId, initial.Player1Id, initial.Player2Id, initial.Snapshot.Step));

        var firstId = Guid.NewGuid();
        try
        {
            await firstTick.Entered;
            Assert.Equal(ReplyReceipt.NotPublished, Send(scheduler, 1, 2, 101));
            Assert.Equal(ReplyReceipt.UnknownGeneration, Send(scheduler, 1, 2, 99));
            var orders = new[] { BattleOrder.Fire(1, 10) };
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, firstId, orders));
            orders[0] = BattleOrder.Move(1, 10);
            firstTick.Release();
            Assert.Equal(101, await fired.Task.WaitAsync(Timeout)); // before AdvanceStep to 102
            await tenthTick.Entered;
            scheduler.StartBattle(2, 1, 2, CreateBattle());
        }
        finally
        {
            firstTick.Release();
            tenthTick.Release();
        }

        await sink.Next(2); // same worker has left A's tenth quantum and is serving another battle
        Assert.Equal(110, battle.Step);
        Assert.False(sink.HasSnapshot(1));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, firstId, [BattleOrder.Fire(1, 10)]));
        Assert.Equal(ReplyReceipt.MessageIdConflict, scheduler.Receiver.Receive(1, 1, 100, firstId, [BattleOrder.Move(1, 10)]));
        Assert.Equal(ReplyReceipt.AlreadyReplied, Send(scheduler, 1, 1, 100));
        Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 2, 100, BattleOrder.Move(2, 20)));
        var resumed = (await sink.Next(1)).Snapshot;
        Assert.Equal(110, resumed.Step);
        Assert.Equal(new Vector2D(19, 1), Assert.Single(resumed.Rockets).Position);
        var oldestTracked = initial.Snapshot.Meteorites.MaxBy(m => m.Id)!;
        Assert.Equal(new Vector2D(10, 5), resumed.Meteorites.Single(m => m.Id == oldestTracked.Id).Position);
        Assert.Equal(new Vector2D(299, 300), resumed.Ships[1].Position);
        Assert.Equal(ReplyReceipt.ClosedGeneration, Send(scheduler, 1, 2, 100));
        Assert.Equal(ReplyReceipt.UnknownGeneration, Send(scheduler, 1, 2, 101));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, firstId, [BattleOrder.Fire(1, 10)]));
        Assert.Equal(ReplyReceipt.MessageIdConflict, scheduler.Receiver.Receive(1, 1, 110, firstId, [BattleOrder.Fire(1, 10)]));
        await game.StopAsync().WaitAsync(Timeout);
    }

    [Fact]
    public async Task PublicationDeliversTheSameSnapshotToTwoIndependentAgents()
    {
        var sink = new TestAgentSink();
        using var scheduler = new BattleScheduler(1, sink);
        var alice = Agent(sink.First.Reader);
        var bob = Agent(sink.Second.Reader);
        var game = scheduler.StartBattle(7, 1, 2, CreateBattle());

        var first = await alice.WaitAsync(Timeout);
        var second = await bob.WaitAsync(Timeout);
        Assert.Equal((7, 1, 0), (first.BattleId, first.PlayerId, first.Snapshot.Step));
        Assert.Equal((7, 2, 0), (second.BattleId, second.PlayerId, second.Snapshot.Step));
        Assert.Same(first.Snapshot, second.Snapshot);
        Assert.Throws<NotSupportedException>(() => ((IList<ShipSnapshot>)first.Snapshot.Ships).Clear());
        var next = await sink.First.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.InRange(next.Snapshot.Step, 1, 10);
        await game.StopAsync().WaitAsync(Timeout);

        Task<AgentSnapshot> Agent(ChannelReader<AgentSnapshot> inbox) => Task.Run(async () =>
        {
            var message = await inbox.ReadAsync().AsTask().WaitAsync(Timeout);
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, message.BattleId, message.PlayerId, message.Snapshot.Step));
            return message;
        });
    }

    [Fact]
    public async Task BothRepliesCloseEarlyIncludingAnEmptyPacketAndConcurrentReplay()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var battle = CreateBattle();
        var tick = new TickGate(battle, 1);
        var game = scheduler.StartBattle(1, 1, 2, battle);
        var sameId = Guid.NewGuid();
        try
        {
            var request = await sink.Next(1);
            var alice = (Player: request.Player1Id, request.Snapshot);
            var bob = (Player: request.Player2Id, request.Snapshot);
            await tick.Entered;
            Assert.Equal(ReplyReceipt.UnknownBattle, Send(scheduler, 404, alice.Player, alice.Snapshot.Step));
            Assert.Equal(ReplyReceipt.NotParticipant, scheduler.Receiver.Receive(1, 3, 0, sameId, []));
            Assert.Equal(ReplyReceipt.WrongOrderPlayer, scheduler.Receiver.Receive(1, alice.Player, 0, sameId,
                [BattleOrder.Move(1, 10), BattleOrder.Move(2, 20)]));
            Assert.Equal(ReplyReceipt.TooManyOrders, scheduler.Receiver.Receive(1, alice.Player, 0, sameId,
                Enumerable.Repeat(BattleOrder.Move(1, 10), Receiver.MaxOrdersPerReply + 1).ToArray()));

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ReplyReceipt> Replay() => Task.Run(async () =>
            {
                await start.Task;
                return scheduler.Receiver.Receive(1, alice.Player, 0, sameId,
                    [BattleOrder.Move(1, 10), BattleOrder.Move(1, 20)]);
            });
            var attempts = new[] { Replay(), Replay() };
            start.SetResult();
            Assert.All(await Task.WhenAll(attempts).WaitAsync(Timeout), result => Assert.Equal(ReplyReceipt.Accepted, result));
            Assert.Equal(ReplyReceipt.MessageIdConflict, scheduler.Receiver.Receive(1, alice.Player, 0, sameId,
                [BattleOrder.Move(1, 20), BattleOrder.Move(1, 10)]));
            Assert.Equal(ReplyReceipt.AlreadyReplied, Send(scheduler, 1, alice.Player, 0));
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, bob.Player, 0, sameId, []));
        }
        finally
        {
            tick.Release();
        }

        var next = (await sink.Next(1)).Snapshot;
        Assert.Equal(2, next.Step);
        Assert.Equal(new Vector2D(2, 1), next.Ships[0].Position);
        Assert.Equal(new Vector2D(300, 300), next.Ships[1].Position);
        var other = scheduler.StartBattle(2, 1, 2, CreateBattle(), workerIndex: 1);
        await sink.Next(2);
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 1, 0, sameId, [BattleOrder.Move(1, 10)]));
        Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 2, 2, 0));
        Assert.Equal(new Vector2D(2, 1), (await sink.Next(2)).Snapshot.Ships[0].Position);
        await other.StopAsync().WaitAsync(Timeout);
        await game.StopAsync().WaitAsync(Timeout);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.ShipPositionChanged);
        var rejected = Assert.Single(battle.Events, e => e.Kind == BattleEventKind.OrderRejected);
        Assert.Equal(OrderResult.ShipNotOwnedByPlayer, rejected.RejectionReason);
    }

    [Fact]
    public async Task LastReplyWhileTenthTickIsExecutingCannotLoseItsWakeup()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(1, sink);
        var battle = CreateBattle(startAt: 100);
        var tick = new TickGate(battle, 110);
        var game = scheduler.StartBattle(1, 1, 2, battle);
        try
        {
            await sink.Next(1);
            await tick.Entered;
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 1, 100));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 2, 100, BattleOrder.Move(2, 20)));
        }
        finally
        {
            tick.Release();
        }

        var next = (await sink.Next(1)).Snapshot;
        Assert.Equal(110, next.Step);
        Assert.Equal(new Vector2D(299, 300), next.Ships[1].Position);
        await game.StopAsync().WaitAsync(Timeout);
    }

    [Fact]
    public async Task ReadyBattlesTakeTurnsOnOneWorkerWhileAnotherWorkerMakesProgress()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var sequence = new ConcurrentQueue<(int Battle, int Step, string? Worker)>();
        Battle Track(int id)
        {
            var battle = CreateBattle();
            battle.EventRecorded += e =>
            {
                if (e.Kind == BattleEventKind.MeteoriteSpawned)
                    sequence.Enqueue((id, battle.Step, Thread.CurrentThread.Name));
            };
            return battle;
        }

        var first = Track(1);
        var firstTick = new TickGate(first, 1);
        scheduler.StartBattle(1, 1, 2, first, workerIndex: 0);
        var second = Track(2);
        var secondLimit = new TickGate(second, 10);
        try
        {
            await firstTick.Entered;
            scheduler.StartBattle(2, 1, 2, second);
            var third = Track(3);
            var thirdTick = new TickGate(third, 1);
            scheduler.StartBattle(3, 1, 2, third);
            try
            {
                await thirdTick.Entered; // B is already scheduled ahead of A's next tick
                Assert.Equal(new (int, int, string?)[] { (1, 1, "Battle worker 0"), (3, 1, "Battle worker 1") }, sequence.ToArray());
            }
            finally
            {
                thirdTick.Release();
            }

            firstTick.Release();
            await secondLimit.Entered;
            Assert.Equal(10, first.Step);
            var sameWorker = sequence.Where(item => item.Worker == "Battle worker 0").ToArray();
            Assert.Equal(new[] { (1, 1), (1, 2), (2, 1), (1, 3), (2, 2) },
                sameWorker.Take(5).Select(item => (item.Battle, item.Step)));
            Assert.Equal(20, sameWorker.Length);
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 2, 1, 0));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 2, 2, 0));
        }
        finally
        {
            firstTick.Release();
            secondLimit.Release();
        }

        Assert.Equal(0, (await sink.Next(2)).Snapshot.Step);
        Assert.Equal(10, (await sink.Next(2)).Snapshot.Step);
        Assert.Equal(10, first.Step);
    }

    [Fact]
    public async Task BlockingCommandDoesNotDelayCommandsOnAnotherWorker()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var command = new Checkpoint();
        var slow = new Battle(new BattleConfig
        {
            ShipCollisionRuleKey = "Collisions.Ship.Blocking",
            CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
            {
                ["Collisions.Ship.Blocking"] = _ => new ActionCommand(command.Hold)
            },
            InitialShips = [new(10, 1, new(1, 1), 0, Fuel: 3), new(20, 2, new(1, 1), Math.PI, Fuel: 3)]
        });
        var blocked = scheduler.StartBattle(1, 1, 2, slow, workerIndex: 0);
        try
        {
            await command.Entered;
            var fast = scheduler.StartBattle(2, 1, 2, CreateBattle(), workerIndex: 1);
            Assert.Equal(0, (await sink.Next(2)).Snapshot.Step);
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 2, 1, 0, BattleOrder.Move(1, 10)));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 2, 2, 0));
            Assert.Equal(new Vector2D(2, 1), (await sink.Next(2)).Snapshot.Ships[0].Position);
            Assert.Equal(1, slow.Step);
            await fast.StopAsync().WaitAsync(Timeout);
            Assert.False(blocked.StopAsync().IsCompleted);
            Assert.Equal(0, scheduler.GetWorkerLoads()[0].WaitingBattles);
        }
        finally
        {
            command.Release();
            await blocked.StopAsync().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task ConcurrentConflictingPacketsCommitOnlyOneBody()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(1, sink);
        var battle = CreateBattle();
        var game = scheduler.StartBattle(1, 1, 2, battle);
        var step = (await sink.Next(1)).Snapshot.Step;
        var id = Guid.NewGuid();
        BattleOrder[] move = [BattleOrder.Move(1, 10)];
        BattleOrder[] fire = [BattleOrder.Fire(1, 10)];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<ReplyReceipt> Compete(BattleOrder[] orders) => Task.Run(async () =>
        {
            await start.Task;
            return scheduler.Receiver.Receive(1, 1, step, id, orders);
        });

        var moveReply = Compete(move);
        var fireReply = Compete(fire);
        start.SetResult();
        var outcomes = await Task.WhenAll(moveReply, fireReply).WaitAsync(Timeout);
        Assert.Single(outcomes, receipt => receipt == ReplyReceipt.Accepted);
        Assert.Single(outcomes, receipt => receipt == ReplyReceipt.MessageIdConflict);
        var moved = outcomes[0] == ReplyReceipt.Accepted;
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, step, id, moved ? move : fire));
        Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 2, step));
        var snapshot = (await sink.Next(1)).Snapshot;
        Assert.Equal(moved ? new Vector2D(2, 1) : new Vector2D(1, 1), snapshot.Ships[0].Position);
        Assert.Equal(moved ? 2 : 1, snapshot.Ships[0].Rockets);
        await game.StopAsync().WaitAsync(Timeout);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.OrderReceived);
    }

    [Fact]
    public async Task TransferBuffersPacketsAtTheBoundaryAndRetryDoesNotConsumeAnId()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink, pendingPacketCapacity: 1);
        var battle = CreateBattle(startAt: 100);
        var oldTick = new TickGate(battle, 101);
        var execution = new ConcurrentQueue<(int? Player, BattleEventKind Kind, string? Worker)>();
        battle.EventRecorded += e =>
        {
            if (e.Kind is BattleEventKind.OrderReceived or BattleEventKind.RocketFired or BattleEventKind.ShipPositionChanged)
                execution.Enqueue((e.PlayerId, e.Kind, Thread.CurrentThread.Name));
        };
        var game = scheduler.StartBattle(1, 1, 2, battle, workerIndex: 0);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Task<bool> transfer;
        try
        {
            await sink.Next(1);
            await oldTick.Entered;
            Assert.True(await game.MoveToAsync(0).WaitAsync(Timeout));
            transfer = game.MoveToAsync(1);
            Assert.False(await game.MoveToAsync(1).WaitAsync(Timeout));
            Assert.False(transfer.IsCompleted);
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, first, [BattleOrder.Fire(1, 10)]));
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, first, [BattleOrder.Fire(1, 10)]));
            Assert.Equal(ReplyReceipt.MessageIdConflict, scheduler.Receiver.Receive(1, 1, 100, first, [BattleOrder.Move(1, 10)]));
            Assert.Equal(ReplyReceipt.RetryLater, scheduler.Receiver.Receive(1, 2, 100, second, [BattleOrder.Move(2, 20)]));
            Assert.Equal(ReplyReceipt.NotPublished, Send(scheduler, 1, 2, 101));
            var independent = scheduler.StartBattle(2, 1, 2, CreateBattle(), workerIndex: 1);
            await sink.Next(2);
            await independent.StopAsync().WaitAsync(Timeout);
            Assert.Empty(execution);
        }
        finally
        {
            oldTick.Release();
        }

        Assert.True(await transfer.WaitAsync(Timeout));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 2, 100, second, [BattleOrder.Move(2, 20)]));
        var next = (await sink.Next(1)).Snapshot;
        Assert.InRange(next.Step, 102, 110);
        Assert.Equal(ReplyReceipt.ClosedGeneration, Send(scheduler, 1, 2, 100));
        Assert.Equal(ReplyReceipt.UnknownGeneration, Send(scheduler, 1, 2, 101));
        Assert.Equal(new (int?, BattleEventKind, string?)[]
        {
            (1, BattleEventKind.OrderReceived, "Battle worker 1"),
            (1, BattleEventKind.RocketFired, "Battle worker 1"),
            (2, BattleEventKind.OrderReceived, "Battle worker 1"),
            (2, BattleEventKind.ShipPositionChanged, "Battle worker 1")
        }, execution.ToArray());
    }

    [Fact]
    public async Task DeliveredAndTransferBufferedPacketsKeepTheirAcceptanceOrder()
    {
        var sink = new SnapshotSink();
        using var source = new BattleDispatchThread("source");
        using var destination = new BattleDispatchThread("destination");
        using var router = new BattleDispatchThread("router");
        var battle = CreateBattle();
        var boundary = new TickGate(battle, 1);
        var commands = new ConcurrentQueue<(int?, int?, string?)>();
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.ShipPositionChanged)
                commands.Enqueue((e.PlayerId, e.ShipId, Thread.CurrentThread.Name));
        };
        var proxy = new GameProxy(1, 1, 2, battle, source, TestServices(router, sink, source, destination), 1);
        proxy.Start();
        try
        {
            await sink.Next(1);
            await boundary.Entered;
            Assert.Equal(ReplyReceipt.Accepted, proxy.Receive(1, 0, Guid.NewGuid(), [BattleOrder.Move(1, 10)], out _));
            // With capacity one the second packet can only fit if the first reached the mailbox.
            var transfer = proxy.MoveToAsync(1);
            Assert.Equal(ReplyReceipt.Accepted, proxy.Receive(2, 0, Guid.NewGuid(), [BattleOrder.Move(2, 20)], out _));
            Assert.Equal(0, router.QueueLength);
            Assert.Empty(commands);
            Assert.False(transfer.IsCompleted);
            boundary.Release();
            Assert.True(await transfer.WaitAsync(Timeout));
            Assert.Equal(2, (await sink.Next(1)).Snapshot.Step);
            Assert.Equal(new (int?, int?, string?)[] { (1, 10, "destination"), (2, 20, "destination") }, commands.ToArray());
        }
        finally
        {
            boundary.Release();
            await proxy.StopAsync().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task ReadyTokenYieldsToAnInTransitPacketAndStaleRouteCannotRestartStoppedBattle()
    {
        var beforeSecondQuantum = new Checkpoint();
        var beforeDelivery = new Checkpoint();
        var beforeStopRoute = new Checkpoint();
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new BattleDispatchThread("source");
        using var worker = new BattleDispatchThread("worker");
        using var router = new BattleDispatchThread("router");
        var sink = new SnapshotSink(request =>
        {
            if (request.Snapshot.Step == 0)
                worker.Post(new ActionCommand(beforeSecondQuantum.Hold));
        });
        var battle = CreateBattle();
        var tick = new TickGate(battle, 2);
        var proxy = new GameProxy(1, 1, 2, battle, source, TestServices(router, sink, source, worker), 2);
        await proxy.FreezeAsync().WaitAsync(Timeout);
        Assert.True(await proxy.MoveToAsync(1).WaitAsync(Timeout));
        proxy.Resume();
        try
        {
            await beforeSecondQuantum.Entered;
            router.Post(new ActionCommand(beforeDelivery.Hold));
            Assert.Equal(ReplyReceipt.Accepted, proxy.Receive(1, 0, Guid.NewGuid(), [BattleOrder.Move(1, 10)], out _));
            await beforeDelivery.Entered;
            Assert.Equal(ReplyReceipt.Accepted, proxy.Receive(2, 0, Guid.NewGuid(), [], out _));
            Assert.Equal(1, router.QueueLength);
            worker.Post(new ActionCommand(() => yielded.SetResult()));
            beforeSecondQuantum.Release();
            await yielded.Task.WaitAsync(Timeout);
            Assert.Equal(0, battle.Step);
            beforeDelivery.Release();

            Assert.Equal(0, (await sink.Next(1)).Snapshot.Step);
            var next = (await sink.Next(1)).Snapshot;
            Assert.Equal(1, next.Step);
            Assert.Equal(new Vector2D(2, 1), next.Ships[0].Position);
            await tick.Entered;
            router.Post(new ActionCommand(beforeStopRoute.Hold));
            router.Post(proxy.Forwarder!); // delayed delivery notification from the old route
            var stop = proxy.StopAsync();
            await beforeStopRoute.Entered;
            tick.Release();
            Assert.Equal(2, (await stop.WaitAsync(Timeout)).Step);
            beforeStopRoute.Release();
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            router.Post(new ActionCommand(() => drained.SetResult()));
            await drained.Task.WaitAsync(Timeout);
            Assert.Equal(0, worker.QueueLength);
        }
        finally
        {
            beforeSecondQuantum.Release();
            beforeDelivery.Release();
            beforeStopRoute.Release();
            tick.Release();
            await proxy.StopAsync().WaitAsync(Timeout);
        }

        Assert.Equal(ReplyReceipt.BattleClosed, proxy.Receive(1, 1, Guid.NewGuid(), [], out _));
        Assert.False(sink.HasSnapshot(1));
    }

    [Fact]
    public async Task MigratingAWaitingBattlePreservesItsLimitReplyAndLocalScope()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var limited = CreateBattle(startAt: 100, cost: 2);
        var unlimited = CreateBattle();
        var first = new TickGate(limited, 101);
        var boundary = new TickGate(limited, 103);
        var last = new TickGate(limited, 110);
        var moveEvents = new ConcurrentQueue<(int? Player, string? Worker)>();
        limited.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.ShipPositionChanged)
                moveEvents.Enqueue((e.PlayerId, Thread.CurrentThread.Name));
        };
        var game = scheduler.StartBattle(1, 1, 2, limited, workerIndex: 0);
        var free = scheduler.StartBattle(2, 1, 2, unlimited, workerIndex: 1);
        try
        {
            await sink.Next(1);
            await sink.Next(2);
            await first.Entered;
            var cheapBefore = await ReplyWithMoves(2, 0);
            Assert.Equal((3, 3), (cheapBefore.Ships[0].Fuel, cheapBefore.Ships[1].Fuel));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 1, 100, BattleOrder.Move(1, 10)));
            first.Release();
            await boundary.Entered;
            Assert.Equal(new (int?, string?)[] { (1, "Battle worker 0") }, moveEvents.ToArray());
            var change = game.MoveToAsync(1);
            Assert.Equal(ReplyReceipt.NotPublished, Send(scheduler, 1, 2, 101));
            boundary.Release();
            Assert.True(await change.WaitAsync(Timeout));
            await last.Entered;
            var pauseProbe = scheduler.StartBattle(3, 1, 2, CreateBattle(), workerIndex: 1);
            last.Release();
            await sink.Next(3);
            Assert.Equal(110, limited.Step);
            Assert.False(sink.HasSnapshot(1));
            Assert.Equal(ReplyReceipt.AlreadyReplied, Send(scheduler, 1, 1, 100));

            Assert.True(await game.MoveToAsync(0).WaitAsync(Timeout)); // transfer an already paused owner
            Assert.True(await free.MoveToAsync(0).WaitAsync(Timeout));
            var cheapAfter = await ReplyWithMoves(2, cheapBefore.Step);
            Assert.Equal((3, 3), (cheapAfter.Ships[0].Fuel, cheapAfter.Ships[1].Fuel));
            Assert.Equal(110, limited.Step);
            Assert.True(await game.MoveToAsync(1).WaitAsync(Timeout));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 2, 100, BattleOrder.Move(2, 20)));
            var costly = (await sink.Next(1)).Snapshot;
            Assert.Equal(110, costly.Step);
            Assert.Equal((1, 1), (costly.Ships[0].Fuel, costly.Ships[1].Fuel));
            Assert.Equal(new (int?, string?)[] { (1, "Battle worker 0"), (2, "Battle worker 1") }, moveEvents.ToArray());
            Assert.Equal(ReplyReceipt.ClosedGeneration, Send(scheduler, 1, 2, 100));
            await pauseProbe.StopAsync().WaitAsync(Timeout);
        }
        finally
        {
            first.Release();
            boundary.Release();
            last.Release();
        }

        async Task<BattleSnapshot> ReplyWithMoves(int gameId, int step)
        {
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, gameId, 1, step, BattleOrder.Move(1, 10)));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, gameId, 2, step, BattleOrder.Move(2, 20)));
            return (await sink.Next(gameId)).Snapshot;
        }
    }

    [Fact]
    public async Task TerminalTickDrainsAcceptedOrdersButCancelsTransferAndDoesNotReopen()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var battle = CreateBattle(collide: true);
        var collision = new TickGate(battle, 1, BattleEventKind.CollisionDetected);
        var game = scheduler.StartBattle(1, 1, 2, battle, workerIndex: 0);
        var id = Guid.NewGuid();
        Task<bool> transfer;
        try
        {
            await sink.Next(1);
            await collision.Entered;
            transfer = game.MoveToAsync(1);
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, id, [BattleOrder.Move(1, 10)]));
        }
        finally
        {
            collision.Release();
        }

        Assert.False(await transfer.WaitAsync(Timeout));
        var final = await game.Completion.WaitAsync(Timeout);
        Assert.Equal((1, BattleStatus.Draw), (final.Step, final.Status));
        Assert.False(sink.HasSnapshot(1));
        Assert.Equal(ReplyReceipt.BattleClosed, Send(scheduler, 1, 2, 0));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, id, [BattleOrder.Move(1, 10)]));
        Assert.Equal(ReplyReceipt.MessageIdConflict, scheduler.Receiver.Receive(1, 1, 0, id, []));
        Assert.Equal(OrderResult.BattleFinished, Assert.Single(battle.Events, e => e.Kind == BattleEventKind.OrderRejected).RejectionReason);
        Assert.Same(final, await game.StopAsync().WaitAsync(Timeout));
        Assert.False(await game.MoveToAsync(1).WaitAsync(Timeout));

        var ended = CreateBattle(collide: true);
        ended.AdvanceStep();
        var endedGame = scheduler.StartBattle(2, 1, 2, ended);
        Assert.Equal(BattleStatus.Draw, (await endedGame.Completion.WaitAsync(Timeout)).Status);
        Assert.False(sink.HasSnapshot(2));
    }

    [Fact]
    public async Task QueuedOwnerYieldsToTransferAndRemovedBattleStaysClosed()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var first = CreateBattle();
        var tick = new TickGate(first, 1);
        scheduler.StartBattle(1, 1, 2, first, workerIndex: 0);
        GameProxy queued;
        Task<bool> transfer;
        var battle = CreateBattle();
        var owner = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.MeteoriteSpawned)
                owner.TrySetResult(Thread.CurrentThread.Name);
        };
        try
        {
            await tick.Entered;
            queued = scheduler.StartBattle(2, 1, 2, battle);
            scheduler.StartBattle(3, 1, 2, CreateBattle(), workerIndex: 1);
            await sink.Next(3);
            transfer = queued.MoveToAsync(1);
            scheduler.StartBattle(4, 1, 2, CreateBattle(), workerIndex: 1);
            await sink.Next(4);
            Assert.False(transfer.IsCompleted);
            Assert.False(sink.HasSnapshot(2));
        }
        finally
        {
            tick.Release();
        }

        Assert.True(await transfer.WaitAsync(Timeout));
        var generation = (await sink.Next(2)).Snapshot.Step;
        Assert.Equal("Battle worker 1", await owner.Task.WaitAsync(Timeout));
        var final = await queued.StopAsync().WaitAsync(Timeout);
        Assert.InRange(final.Step, 1, 10);
        Assert.Equal(ReplyReceipt.BattleClosed, Send(scheduler, 2, 1, generation));
        Assert.Same(final, await queued.StopAsync().WaitAsync(Timeout));
        Assert.False(sink.HasSnapshot(2));
    }

    [Fact]
    public async Task FaultedGameClosesAdmissionAndItsWorkerContinues()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(1, sink);
        var battle = CreateBattle();
        var failure = new InvalidOperationException("test collision callback");
        battle.EventRecorded += _ => throw failure;
        var broken = scheduler.StartBattle(1, 1, 2, battle);
        await sink.Next(1);
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(async () => await broken.Completion.WaitAsync(Timeout));
        Assert.Same(failure, actual);
        Assert.Equal(ReplyReceipt.BattleClosed, Send(scheduler, 1, 1, 0));

        var good = scheduler.StartBattle(2, 1, 2, CreateBattle());
        Assert.Equal(0, (await sink.Next(2)).Snapshot.Step);
        await good.StopAsync().WaitAsync(Timeout);
    }

    [Fact]
    public async Task OnlyOneSchedulerCanClaimABattleAndIdsCannotBeReused()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(1, sink);
        using var otherScheduler = new BattleScheduler(1, new SnapshotSink());
        var battle = CreateBattle();
        battle.Submit(BattleOrder.Move(1, 10));
        Assert.Throws<InvalidOperationException>(() => scheduler.StartBattle(1, 1, 2, battle));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        var game = scheduler.StartBattle(1, 1, 2, battle);
        await sink.Next(1);
        Assert.Throws<InvalidOperationException>(() => scheduler.StartBattle(1, 1, 2, CreateBattle()));
        Assert.Throws<InvalidOperationException>(() => otherScheduler.StartBattle(2, 1, 2, battle));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => game.MoveToAsync(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.StartBattle(2, 1, 1, CreateBattle()));
        Assert.Throws<ArgumentNullException>(() => scheduler.Receiver.Receive(1, 1, 0, Guid.NewGuid(), null!));
        scheduler.Dispose();
        Assert.True(game.Completion.IsCompletedSuccessfully);
        Assert.Throws<ObjectDisposedException>(() => scheduler.StartBattle(2, 1, 2, CreateBattle()));
    }

    internal static Battle CreateBattle(int startAt = 0, int? cost = null, bool collide = false)
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 512,
            Height = 512,
            MovementFuelCost = cost,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(0, 5), 0)],
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0, Fuel: 3, Rockets: 2),
                new ShipSpawn(20, 2, collide ? new(1, 1) : new(300, 300), Math.PI, Fuel: 3)
            ]
        });
        for (var step = 0; step < startAt; step++)
            battle.AdvanceStep();
        return battle;
    }

    private static ReplyReceipt Send(BattleScheduler scheduler, int battle, int player, int step, params BattleOrder[] orders) =>
        scheduler.Receiver.Receive(battle, player, step, Guid.NewGuid(), orders);

    private static BattleScheduleServices TestServices(BattleDispatchThread router, SnapshotSink sink,
        params BattleDispatchThread[] workers) =>
        new(new Lazy<BattleDispatchThread>(router), sink, TimeProvider.System, TimeSpan.FromMinutes(1),
            (game, id) => game.MoveToAsync(workers[id]), (_, _) => { });

    private sealed class TickGate
    {
        private readonly Checkpoint checkpoint = new();

        public TickGate(Battle battle, int step, BattleEventKind kind = BattleEventKind.MeteoriteSpawned)
        {
            battle.EventRecorded += e =>
            {
                if (e.Kind == kind && battle.Step == step)
                    checkpoint.Hold();
            };
        }

        public Task Entered => checkpoint.Entered;

        public void Release() => checkpoint.Release();
    }

    private sealed class Checkpoint
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => entered.Task.WaitAsync(Timeout);

        public void Hold()
        {
            entered.TrySetResult();
            released.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
        }

        public void Release() => released.TrySetResult();
    }

    private sealed class SnapshotSink(Action<BattleSnapshotRequest>? onPublish = null) : IBattleSnapshotSink
    {
        private readonly ConcurrentDictionary<int, Channel<BattleSnapshotRequest>> battles = new();

        public void Enqueue(BattleSnapshotRequest request)
        {
            onPublish?.Invoke(request);
            ForBattle(request.BattleId).Writer.TryWrite(request);
        }

        public Task<BattleSnapshotRequest> Next(int battle) =>
            ForBattle(battle).Reader.ReadAsync().AsTask().WaitAsync(Timeout);

        public bool HasSnapshot(int battle) => ForBattle(battle).Reader.TryPeek(out _);

        private Channel<BattleSnapshotRequest> ForBattle(int battle) =>
            battles.GetOrAdd(battle, _ => Channel.CreateUnbounded<BattleSnapshotRequest>());
    }

    private sealed record AgentSnapshot(int BattleId, int PlayerId, BattleSnapshot Snapshot);

    private sealed class TestAgentSink : IBattleSnapshotSink
    {
        public Channel<AgentSnapshot> First { get; } = Channel.CreateUnbounded<AgentSnapshot>();
        public Channel<AgentSnapshot> Second { get; } = Channel.CreateUnbounded<AgentSnapshot>();

        public void Enqueue(BattleSnapshotRequest request)
        {
            First.Writer.TryWrite(new(request.BattleId, request.Player1Id, request.Snapshot));
            Second.Writer.TryWrite(new(request.BattleId, request.Player2Id, request.Snapshot));
        }
    }
}
