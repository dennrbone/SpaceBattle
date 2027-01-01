using System.Collections.Concurrent;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed partial class BattleSchedulerTests
{
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AddsWorkersAndRetiresIdleWorkersWithoutReusingIds()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(1, sink);
        Assert.False(await scheduler.RemoveWorkerAsync(0));
        Assert.False(await scheduler.RemoveWorkerAsync(99));
        Assert.Null(scheduler.GetWorkerState(-1));
        var added = scheduler.AddWorker();
        Assert.Equal(1, added);
        Assert.Equal(BattleWorkerState.Available, scheduler.GetWorkerState(added));

        var game = scheduler.StartBattle(7, 1, 2, CreateBattle(), workerIndex: added);
        await sink.Next(7);
        Assert.Equal(1, scheduler.GetWorkerLoads().Single(load => load.WorkerId == added).AssignedBattles);
        Assert.True(await game.MoveToAsync(0).WaitAsync(Timeout));
        Assert.True(await scheduler.RemoveWorkerAsync(added).WaitAsync(Timeout));
        Assert.False(await scheduler.RemoveWorkerAsync(added));
        Assert.False(await game.MoveToAsync(added));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => game.MoveToAsync(99));
        Assert.Equal(BattleWorkerState.Stopped, scheduler.GetWorkerState(added));
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.StartBattle(8, 1, 2, CreateBattle(), workerIndex: added));
        Assert.Equal(2, scheduler.AddWorker());

        scheduler.Dispose();
        Assert.Equal(BattleEndReason.Stopped, game.EndReason);
        Assert.Equal(BattleWorkerState.Stopped, scheduler.GetWorkerState(0));
        Assert.Empty(scheduler.GetWorkerLoads());
        Assert.False(await scheduler.RemoveWorkerAsync(0));
        Assert.Throws<ObjectDisposedException>(() => scheduler.AddWorker());
    }

    [Fact]
    public async Task RetirementReassignsActiveAndWaitingBattlesWithoutLosingTheirReplies()
    {
        var sink = new SnapshotSink();
        var time = new ManualClock();
        using var scheduler = new BattleScheduler(2, sink, ReplyTimeout, time, pendingPacketCapacity: 1);
        var waitingBattle = CreateBattle(startAt: 100, cost: 2);
        var waiting = await PauseAt110(scheduler, sink, 1, waitingBattle, worker: 0);
        var accepted = Guid.NewGuid();
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, accepted, [BattleOrder.Move(1, 10)]));
        Assert.Equal(1, scheduler.GetWorkerLoads()[0].WaitingBattles);

        var movingBattle = CreateBattle(startAt: 100, cost: 1);
        var oldTick = new TickGate(movingBattle, 101);
        var moves = new ConcurrentQueue<(int?, string?)>();
        movingBattle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.ShipPositionChanged)
                moves.Enqueue((e.PlayerId, Thread.CurrentThread.Name));
        };
        scheduler.StartBattle(2, 1, 2, movingBattle, workerIndex: 0);
        var retry = Guid.NewGuid();
        Task<bool> retirement;
        Task<bool> duplicate;
        try
        {
            await sink.Next(2);
            await oldTick.Entered;
            retirement = scheduler.RemoveWorkerAsync(0);
            duplicate = scheduler.RemoveWorkerAsync(0);
            Assert.False(duplicate.IsCompleted);
            Assert.Equal(BattleWorkerState.Draining, scheduler.GetWorkerState(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.StartBattle(3, 1, 2, CreateBattle(), workerIndex: 0));
            var other = scheduler.StartBattle(3, 1, 2, CreateBattle(collide: true));
            await other.Completion.WaitAsync(Timeout); // new registrations are placed on worker 1
            Assert.False(await waiting.MoveToAsync(0));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 2, 1, 100, BattleOrder.Move(1, 10)));
            Assert.Equal(ReplyReceipt.RetryLater, scheduler.Receiver.Receive(2, 2, 100, retry, [BattleOrder.Move(2, 20)]));
            Assert.Empty(moves);
        }
        finally
        {
            oldTick.Release();
        }

        Assert.True(await retirement.WaitAsync(Timeout));
        Assert.False(await duplicate.WaitAsync(Timeout));
        Assert.Equal(BattleWorkerState.Stopped, scheduler.GetWorkerState(0));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 2, 100, retry, [BattleOrder.Move(2, 20)]));
        Assert.Equal((2, 2), Fuel((await sink.Next(2)).Snapshot));
        Assert.Equal(new (int?, string?)[] { (1, "Battle worker 1"), (2, "Battle worker 1") }, moves.ToArray());

        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, accepted, [BattleOrder.Move(1, 10)]));
        Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 2, 100, BattleOrder.Move(2, 20)));
        var resumed = (await sink.Next(1)).Snapshot;
        Assert.Equal(110, resumed.Step);
        Assert.Equal((1, 1), Fuel(resumed));
        Assert.Equal(1, Assert.Single(scheduler.GetWorkerLoads()).WorkerId);
    }

    [Fact]
    public async Task RetirementCancelsInboundTransferButWaitsForAnExistingOutboundTransfer()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(3, sink);
        var battle0 = CreateBattle();
        var battle1 = CreateBattle();
        var boundary0 = new TickGate(battle0, 1);
        var boundary1 = new TickGate(battle1, 1);
        var game0 = scheduler.StartBattle(0, 1, 2, battle0, workerIndex: 0);
        var game1 = scheduler.StartBattle(1, 1, 2, battle1, workerIndex: 1);
        Task<bool> outgoing;
        Task<bool> retirement;
        try
        {
            await Task.WhenAll(boundary0.Entered, boundary1.Entered);
            var incoming = game0.MoveToAsync(1);
            outgoing = game1.MoveToAsync(2);
            retirement = scheduler.RemoveWorkerAsync(1);
            Assert.False(await incoming.WaitAsync(Timeout));
            Assert.True(await game0.MoveToAsync(0));
            Assert.False(await game0.MoveToAsync(1));
            Assert.False(retirement.IsCompleted);
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 0, 1, 0, BattleOrder.Move(1, 10)));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 0, 2, 0));
        }
        finally
        {
            boundary0.Release();
            boundary1.Release();
        }

        Assert.True(await outgoing.WaitAsync(Timeout));
        Assert.True(await retirement.WaitAsync(Timeout));
        Assert.True(await game1.MoveToAsync(2));
        Assert.Equal(0, (await sink.Next(0)).Snapshot.Step);
        Assert.Equal(new Vector2D(2, 1), (await sink.Next(0)).Snapshot.Ships[0].Position);
    }

    [Fact]
    public async Task RetirementAndShutdownFinishWhenAnInFlightBattleEndsInsteadOfTransferring()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var battle = CreateBattle(collide: true);
        var collision = new TickGate(battle, 1, BattleEventKind.CollisionDetected);
        var game = scheduler.StartBattle(1, 1, 2, battle, workerIndex: 0);
        var message = Guid.NewGuid();
        Task<bool> retirement;
        Task shutdown;
        try
        {
            await collision.Entered;
            retirement = scheduler.RemoveWorkerAsync(0);
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, message, [BattleOrder.Move(1, 10)]));
            shutdown = Task.Run(scheduler.Dispose);
        }
        finally
        {
            collision.Release();
        }

        Assert.True(await retirement.WaitAsync(Timeout));
        await shutdown.WaitAsync(Timeout);
        Assert.Equal(BattleStatus.Draw, (await game.Completion.WaitAsync(Timeout)).Status);
        Assert.Equal(OrderResult.BattleFinished, Assert.Single(battle.Events, e => e.Kind == BattleEventKind.OrderRejected).RejectionReason);
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, message, [BattleOrder.Move(1, 10)]));
        Assert.Empty(scheduler.GetWorkerLoads());
    }

    [Fact]
    public async Task PauseWithoutDeadlineSurvivesElapsedTimeAndTransfer()
    {
        var sink = new SnapshotSink();
        var clock = new ManualClock();
        using var scheduler = new BattleScheduler(2, sink, System.Threading.Timeout.InfiniteTimeSpan, clock);
        var battle = CreateBattle(startAt: 100);
        var game = await PauseAt110(scheduler, sink, 1, battle);
        Assert.Equal(1, scheduler.GetWorkerLoads()[0].WaitingBattles);
        Assert.Equal(0, clock.TimerCount);
        clock.Advance(TimeSpan.FromDays(1))();

        Assert.True(await game.MoveToAsync(1).WaitAsync(Timeout));
        Assert.Equal(1, scheduler.GetWorkerLoads()[1].WaitingBattles);
        Assert.False(game.Completion.IsCompleted);
        Assert.Equal(110, battle.Step);
        Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 1, 100));
        Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 2, 100));
        Assert.Equal(110, (await sink.Next(1)).Snapshot.Step);
    }

    [Fact]
    public async Task LastReplyBeforeDeadlineResumesAndCancelsItsTimer()
    {
        var sink = new SnapshotSink();
        var time = new ManualClock();
        using var scheduler = new BattleScheduler(1, sink, ReplyTimeout, time);
        var battle = CreateBattle(startAt: 100);
        var tick111 = new TickGate(battle, 111);
        var game = await PauseAt110(scheduler, sink, 1, battle);
        try
        {
            time.Advance(ReplyTimeout - TimeSpan.FromSeconds(1))();
            time.Advance(TimeSpan.Zero, early: true)(); // the remaining second must be rescheduled
            Assert.Null(game.EndReason);
            Assert.Equal(110, battle.Step);
            var stale = time.Advance(TimeSpan.Zero, early: true);
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 1, 100, BattleOrder.Move(1, 10)));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 1, 2, 100));
            var resumed = (await sink.Next(1)).Snapshot;
            Assert.Equal((110, new Vector2D(2, 1)), (resumed.Step, resumed.Ships[0].Position));
            await tick111.Entered;
            Assert.Equal(0, time.TimerCount);
            stale();
            Assert.Null(game.EndReason);
        }
        finally
        {
            tick111.Release();
        }
    }

    [Fact]
    public async Task DeadlineIsNotExtendedByReplayOrInvalidRepliesAndRejectsLateReplyBeforeCallback()
    {
        var sink = new SnapshotSink();
        var time = new ManualClock();
        using var scheduler = new BattleScheduler(2, sink, ReplyTimeout, time);
        var battle = CreateBattle(startAt: 100);
        var game = await PauseAt110(scheduler, sink, 1, battle);
        var accepted = Guid.NewGuid();
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, accepted, [BattleOrder.Move(1, 10)]));
        time.Advance(TimeSpan.FromSeconds(9))();
        Assert.True(await game.MoveToAsync(1).WaitAsync(Timeout)); // moving does not reset the deadline
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, accepted, [BattleOrder.Move(1, 10)]));
        Assert.Equal(ReplyReceipt.MessageIdConflict, scheduler.Receiver.Receive(1, 1, 100, accepted, []));
        Assert.Equal(ReplyReceipt.AlreadyReplied, Send(scheduler, 1, 1, 100));
        Assert.Equal(ReplyReceipt.WrongOrderPlayer, Send(scheduler, 1, 2, 100, BattleOrder.Move(1, 10)));
        Assert.Equal(ReplyReceipt.NotPublished, Send(scheduler, 1, 2, 101));
        Assert.Equal(ReplyReceipt.UnknownGeneration, Send(scheduler, 1, 2, 99));
        Assert.Null(game.EndReason);

        var callback = time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ReplyReceipt.BattleClosed, Send(scheduler, 1, 2, 100)); // callback has not run yet
        var final = await game.Completion.WaitAsync(Timeout);
        callback();
        Assert.Equal(BattleEndReason.ReplyTimeout, game.EndReason);
        Assert.Equal((110, new Vector2D(2, 1)), (final.Step, final.Ships[0].Position));
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.ShipPositionChanged);
        Assert.Equal(0, time.TimerCount);
        Assert.False(sink.HasSnapshot(1));
        Assert.All(scheduler.GetWorkerLoads(), load => Assert.Equal(0, load.AssignedBattles));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, accepted, [BattleOrder.Move(1, 10)]));
        Assert.Equal(ReplyReceipt.MessageIdConflict, scheduler.Receiver.Receive(1, 1, 100, accepted, []));
        Assert.Equal(ReplyReceipt.NotParticipant, scheduler.Receiver.Receive(1, 3, 100, accepted, []));
        Assert.Equal(ReplyReceipt.BattleClosed, Send(scheduler, 1, 2, 100));
        Assert.Throws<InvalidOperationException>(() => scheduler.StartBattle(1, 1, 2, CreateBattle()));
    }

    [Fact]
    public async Task RetirementWaitsForTimedOutBattleToDrainBeforeStoppingItsWorker()
    {
        var sink = new SnapshotSink();
        var time = new ManualClock();
        using var scheduler = new BattleScheduler(2, sink, ReplyTimeout, time);
        var battle = CreateBattle(startAt: 100);
        var drain = new Checkpoint();
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.OrderReceived)
                drain.Hold();
        };
        var game = await PauseAt110(scheduler, sink, 1, battle);
        var id = Guid.NewGuid();
        Task<bool> retirement;
        try
        {
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, id, [BattleOrder.Move(1, 10)]));
            time.Advance(ReplyTimeout)();
            await drain.Entered;
            retirement = scheduler.RemoveWorkerAsync(0);
            Assert.False(retirement.IsCompleted);
            Assert.Equal(BattleEndReason.ReplyTimeout, game.EndReason);
            Assert.False(await game.MoveToAsync(1));
            Assert.Equal(ReplyReceipt.BattleClosed, Send(scheduler, 1, 2, 100));
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 100, id, [BattleOrder.Move(1, 10)]));
        }
        finally
        {
            drain.Release();
        }

        Assert.True(await retirement.WaitAsync(Timeout));
        var final = await game.Completion.WaitAsync(Timeout);
        Assert.Equal((110, new Vector2D(2, 1)), (final.Step, final.Ships[0].Position));
        Assert.Equal(BattleWorkerState.Stopped, scheduler.GetWorkerState(0));
        Assert.Equal(0, Assert.Single(scheduler.GetWorkerLoads()).AssignedBattles);
        Assert.False(await game.MoveToAsync(1));
    }

    [Fact]
    public async Task TimeoutCancelsPendingHandoffAndDrainsItsBufferedPacketOnTheOldOwner()
    {
        var sink = new SnapshotSink();
        var clock = new ManualClock();
        var pauseReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdRoute = new Checkpoint();
        var holdDrain = new Checkpoint();
        using var source = new BattleDispatchThread("source");
        using var target = new BattleDispatchThread("target");
        using var router = new BattleDispatchThread("router");
        var services = new BattleScheduleServices(new Lazy<BattleDispatchThread>(router), sink, clock, ReplyTimeout,
            (game, _) => game.MoveToAsync(target), (_, _) => { });
        var battle = CreateBattle(startAt: 100);
        var owner = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.MeteoriteSpawned && battle.Step == 110)
                source.Post(new ActionCommand(() => pauseReached.SetResult()));
            if (e.Kind == BattleEventKind.ShipPositionChanged)
                owner.SetResult(Thread.CurrentThread.Name);
        };
        var game = new GameProxy(1, 1, 2, battle, source, services, pendingPacketCapacity: 1);
        game.Start();
        try
        {
            await pauseReached.Task.WaitAsync(Timeout);
            Assert.Equal(100, (await sink.Next(1)).Snapshot.Step);
            router.Post(new ActionCommand(holdRoute.Hold));
            var draining = game.VacateAsync(source, target);
            await holdRoute.Entered;
            Assert.Equal(1, router.QueueLength);
            var id = Guid.NewGuid();
            Assert.Equal(ReplyReceipt.Accepted, game.Receive(1, 100, id, [BattleOrder.Move(1, 10)], out _));
            // Cancelling the first handoff restores direct delivery even while the router is blocked.
            source.Post(new ActionCommand(holdDrain.Hold));
            await holdDrain.Entered;
            clock.Advance(ReplyTimeout)();
            Assert.False(draining.IsCompleted);
            Assert.Equal(ReplyReceipt.BattleClosed, game.Receive(2, 100, Guid.NewGuid(), [], out _));
            holdDrain.Release();

            await draining.WaitAsync(Timeout);
            Assert.Equal("source", await owner.Task.WaitAsync(Timeout));
            Assert.Equal(110, (await game.Completion.WaitAsync(Timeout)).Step);
            Assert.Equal(ReplyReceipt.Accepted, game.Receive(1, 100, id, [BattleOrder.Move(1, 10)], out _));
            Assert.False(sink.HasSnapshot(1));
        }
        finally
        {
            holdDrain.Release();
            holdRoute.Release();
            await game.StopAsync().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task NaturalCompletionRetainsOnlyTheReceiptRouteAndCannotRestartTheBattle()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(1, sink);
        var battle = CreateBattle(collide: true);
        var collision = new TickGate(battle, 1, BattleEventKind.CollisionDetected);
        var game = scheduler.StartBattle(1, 1, 2, battle);
        var message = Guid.NewGuid();
        try
        {
            await collision.Entered;
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, message, []));
        }
        finally
        {
            collision.Release();
        }

        Assert.Equal(BattleStatus.Draw, (await game.Completion.WaitAsync(Timeout)).Status);
        Assert.Equal(BattleEndReason.Natural, game.EndReason);
        Assert.Equal(0, Assert.Single(scheduler.GetWorkerLoads()).AssignedBattles);
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, message, []));
        Assert.Equal(ReplyReceipt.BattleClosed, scheduler.Receiver.Receive(1, 2, 0, message, []));
        Assert.Throws<InvalidOperationException>(() => scheduler.StartBattle(1, 1, 2, CreateBattle()));
        Assert.Throws<InvalidOperationException>(() => scheduler.StartBattle(2, 1, 2, battle));
    }

    [Fact]
    public async Task CrossingTransfersDeliverBothFifosOnceOnTheNewOwners()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var traces = new[] { new ConcurrentQueue<(int?, string?)>(), new ConcurrentQueue<(int?, string?)>() };
        var battles = new[] { CreateBattle(startAt: 100, cost: 1), CreateBattle(startAt: 100, cost: 2) };
        var boundaries = battles.Select(battle => new TickGate(battle, 101)).ToArray();
        var games = new GameProxy[2];
        for (var index = 0; index < battles.Length; index++)
        {
            var trace = traces[index];
            battles[index].EventRecorded += e =>
            {
                if (e.Kind == BattleEventKind.ShipPositionChanged)
                    trace.Enqueue((e.PlayerId, Thread.CurrentThread.Name));
            };
            games[index] = scheduler.StartBattle(index + 1, 1, 2, battles[index], workerIndex: index);
        }

        Task<bool>[] swaps;
        var id = Guid.NewGuid();
        try
        {
            await Task.WhenAll(boundaries.Select(boundary => boundary.Entered));
            swaps = [games[0].MoveToAsync(1), games[1].MoveToAsync(0)];
            for (var battleId = 1; battleId <= 2; battleId++)
            {
                Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(battleId, 2, 100, id, [BattleOrder.Move(2, 20)]));
                Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(battleId, 1, 100, id, [BattleOrder.Move(1, 10)]));
                Assert.False(swaps[battleId - 1].IsCompleted);
                Assert.Empty(traces[battleId - 1]);
            }
        }
        finally
        {
            foreach (var boundary in boundaries)
                boundary.Release();
        }

        Assert.All(await Task.WhenAll(swaps).WaitAsync(Timeout), swapped => Assert.True(swapped));
        for (var battleId = 1; battleId <= 2; battleId++)
        {
            Assert.Equal(100, (await sink.Next(battleId)).Snapshot.Step);
            var response = (await sink.Next(battleId)).Snapshot;
            Assert.Equal((102, (3 - battleId, 3 - battleId)), (response.Step, Fuel(response)));
            var thread = $"Battle worker {2 - battleId}";
            Assert.Equal(new (int?, string?)[] { (2, thread), (1, thread) }, traces[battleId - 1].ToArray());
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(battleId, 1, 100, id, [BattleOrder.Move(1, 10)]));
        }
    }

    [Fact]
    public async Task FullBatchesAndRepeatedRepliesCannotStarveAnotherReadyBattle()
    {
        var sink = new SnapshotSink();
        using var scheduler = new BattleScheduler(2, sink);
        var hot = CreateBattle();
        var ordinary = CreateBattle();
        var hotTick = new TickGate(hot, 1);
        var ordinaryTick = new TickGate(ordinary, 1);
        var rotations = new ConcurrentQueue<int>();
        hot.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.ShipDirectionChanged)
                rotations.Enqueue(hot.Step);
        };
        scheduler.StartBattle(1, 1, 2, hot, workerIndex: 0);
        try
        {
            await hotTick.Entered;
            scheduler.StartBattle(2, 1, 2, ordinary, workerIndex: 0);
            ReplyWithFullBatches(0);
            var probe = scheduler.StartBattle(3, 1, 2, CreateBattle(collide: true), workerIndex: 1);
            await probe.Completion.WaitAsync(Timeout); // ordinary is queued and both hot packets are routed
            var worker = scheduler.GetWorkerLoads().Single(load => load.WorkerId == 0);
            Assert.Equal((2, 1, 0, 1), (worker.AssignedBattles, worker.ReadyBattles, worker.WaitingBattles, worker.QueueLength));
            hotTick.Release();
            await ordinaryTick.Entered;
            Assert.Equal(2, hot.Step);
            Assert.Equal(2 * Receiver.MaxOrdersPerReply, rotations.Count);
            Assert.All(rotations, step => Assert.Equal(1, step));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 2, 1, 0, BattleOrder.Move(1, 10)));
            Assert.Equal(ReplyReceipt.Accepted, Send(scheduler, 2, 2, 0));
            ordinaryTick.Release();
            Assert.Equal(0, (await sink.Next(1)).Snapshot.Step);
            var nextHot = (await sink.Next(1)).Snapshot;
            ReplyWithFullBatches(nextHot.Step);
        }
        finally
        {
            hotTick.Release();
            ordinaryTick.Release();
        }

        Assert.Equal(0, (await sink.Next(2)).Snapshot.Step);
        Assert.Equal(new Vector2D(2, 1), (await sink.Next(2)).Snapshot.Ships[0].Position);

        void ReplyWithFullBatches(int step)
        {
            for (var player = 1; player <= 2; player++)
            {
                var id = Guid.NewGuid();
                var orders = Enumerable.Repeat(BattleOrder.RotateClockwise(player, player * 10), Receiver.MaxOrdersPerReply).ToArray();
                Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, player, step, id, orders));
                for (var replay = 0; replay < 20; replay++)
                    Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, player, step, id, orders));
            }
        }
    }

    private static async Task<GameProxy> PauseAt110(BattleScheduler scheduler, SnapshotSink sink, int id, Battle battle, int worker = 0)
    {
        var tenth = new TickGate(battle, 110);
        var game = scheduler.StartBattle(id, 1, 2, battle, workerIndex: worker);
        GameProxy probe;
        try
        {
            Assert.Equal(100, (await sink.Next(id)).Snapshot.Step);
            await tenth.Entered;
            probe = scheduler.StartBattle(-id, 1, 2, CreateBattle(collide: true), workerIndex: worker);
        }
        finally
        {
            tenth.Release();
        }

        await probe.Completion.WaitAsync(Timeout);
        Assert.Equal(110, battle.Step);
        return game;
    }

    private static (int, int) Fuel(BattleSnapshot snapshot) => (snapshot.Ships[0].Fuel, snapshot.Ships[1].Fuel);

    private sealed class ManualClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (gate)
                return ticks;
        }

        public int TimerCount
        {
            get
            {
                lock (gate)
                    return timers.Count;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                var timer = new ManualTimer(this, callback, state);
                timers.Add(timer);
                timer.Change(dueTime, period);
                return timer;
            }
        }

        // Capturing and invoking separately models an already queued timer callback.
        public Action Advance(TimeSpan by, bool early = false)
        {
            ManualTimer[] ready;
            lock (gate)
            {
                ticks += by.Ticks;
                ready = timers.Where(timer => early || timer.Due <= ticks).ToArray();
                foreach (var timer in ready)
                    timer.Due = long.MaxValue;
            }

            return () =>
            {
                foreach (var timer in ready)
                    timer.Callback(timer.State);
            };
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public long Due { get; set; }
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                    Due = clock.ticks + dueTime.Ticks;
                return true;
            }

            public void Dispose()
            {
                lock (clock.gate)
                    clock.timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
