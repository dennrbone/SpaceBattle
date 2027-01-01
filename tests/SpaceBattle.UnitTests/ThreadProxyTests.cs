using System.Collections.Concurrent;
using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class ThreadProxyTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly BattleOrder First = BattleOrder.Move(1, 10);
    private static readonly BattleOrder Second = BattleOrder.Move(2, 20);

    [Fact]
    public async Task OriginalIdForwardsOnceAfterRepeatedMovesAndRetirementWithoutAffectingItsNeighbour()
    {
        var sink = new Sink();
        using var scheduler = new BattleScheduler(2, sink);
        var receiver = scheduler.Receiver;
        var (game, battle) = await Waiting(scheduler, sink, 6);
        var (neighbour, other) = await Waiting(scheduler, sink, 8);
        var initial = game.ReadLoad().Owner;
        Assert.Same(initial, neighbour.ReadLoad().Owner);
        Assert.Equal(2, scheduler.AddWorker());
        Assert.Same(initial, neighbour.ReadLoad().Owner);
        var id = Guid.NewGuid();
        Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(8, 1, 0, id, [First]));
        Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(8, 2, 0, Guid.NewGuid(), []));
        Assert.Equal(new Vector2D(2, 1), (await sink.Next(8)).Ships[0].Position);
        await neighbour.FreezeAsync().WaitAsync(Limit);
        Assert.Single(other.Events, e => e.Kind == BattleEventKind.ShipPositionChanged);
        Assert.True(await game.MoveToAsync(0).WaitAsync(Limit));
        Assert.Null(game.Forwarder);
        Assert.False(scheduler.Router.IsValueCreated);

        Assert.True(await game.MoveToAsync(1).WaitAsync(Limit));
        var route = Assert.IsAssignableFrom<ICommand>(game.Forwarder);
        Assert.True(await game.MoveToAsync(2).WaitAsync(Limit));
        Assert.True(await game.MoveToAsync(0).WaitAsync(Limit));
        Assert.Same(initial, game.ReadLoad().Owner);
        Assert.Same(route, game.Forwarder);
        Assert.Null(neighbour.Forwarder);
        neighbour.Resume();
        Assert.True(await scheduler.RemoveWorkerAsync(0).WaitAsync(Limit));
        Assert.Equal(BattleWorkerState.Stopped, scheduler.GetWorkerState(0));
        Assert.False(await game.MoveToAsync(0).WaitAsync(Limit));
        Assert.Same(route, game.Forwarder);
        Assert.Equal(10, battle.Step);
        Assert.Equal(0, receiver.GetOpenRequest(6, 2)!.Snapshot.Step);

        var moves = new ConcurrentQueue<string?>();
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.ShipPositionChanged)
                moves.Enqueue(Thread.CurrentThread.Name);
        };
        var router = scheduler.Router.Value;
        var block = new BarrierCommand();
        try
        {
            router.Post(block);
            await block.Entered;
            Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(6, 1, 0, id, [First]));
            Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(6, 1, 0, id, [First]));
            Assert.Equal(ReplyReceipt.MessageIdConflict, receiver.Receive(6, 1, 0, id, []));
            Assert.Equal(ReplyReceipt.AlreadyReplied, receiver.Receive(6, 1, 0, Guid.NewGuid(), []));
            Assert.Equal(ReplyReceipt.NotParticipant, receiver.Receive(6, 3, 0, id, []));
            Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(6, 2, 0, id, []));
            Assert.Equal(1, router.QueueLength);
            await Fence(game.ReadLoad().Owner!);
            Assert.Empty(moves);
            Assert.Equal(10, battle.Step);
        }
        finally
        {
            block.Release();
        }
        var next = await sink.Next(6);
        Assert.Equal((10, new Vector2D(2, 1)), (next.Step, next.Ships[0].Position));
        Assert.Equal("Battle worker 1", Assert.Single(moves));
        var alice = receiver.GetBattleFinished(6, 1)!;
        var bob = receiver.GetBattleFinished(6, 2)!;
        var final = await game.StopAsync().WaitAsync(Limit);
        Assert.Same(final, (await alice.WaitAsync(Limit)).Snapshot);
        Assert.Same(final, (await bob.WaitAsync(Limit)).Snapshot);
        Assert.Null(game.Forwarder);
        router.Post(route);
        await Fence(router);
        Assert.Null(game.ReadLoad().Owner);
        Assert.Equal(ReplyReceipt.BattleClosed, receiver.Receive(6, 1, 10, Guid.NewGuid(), []));
        Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(6, 1, 0, id, [First]));
        Assert.Single(moves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviousDeliveryYieldsToRunningOrQueuedOwnerAndRetryPreservesBothOrders(bool queued)
    {
        var sink = new Sink();
        using var scheduler = new BattleScheduler(3, sink, pendingPacketCapacity: 1);
        var battle = BattleSchedulerTests.CreateBattle();
        var firstTick = new BarrierCommand();
        var secondTick = new BarrierCommand();
        var beforeTurn = new BarrierCommand();
        var beforeDelivery = new BarrierCommand();
        var execution = new ConcurrentQueue<(int?, BattleEventKind, string?)>();
        var executing = 0;
        battle.EventRecorded += e =>
        {
            Assert.Equal(1, Interlocked.Increment(ref executing));
            try
            {
                Assert.Same(battle.Scope, BattleScope.Current);
                if (e.Kind == BattleEventKind.MeteoriteSpawned && battle.Step == 1)
                    firstTick.Execute();
                if (e.Kind == BattleEventKind.MeteoriteSpawned && battle.Step == 2)
                    secondTick.Execute();
                if (e.Kind is BattleEventKind.ShipPositionChanged or BattleEventKind.ShipDirectionChanged)
                    execution.Enqueue((e.PlayerId, e.Kind, Thread.CurrentThread.Name));
            }
            finally
            {
                Interlocked.Decrement(ref executing);
            }
        };
        var game = scheduler.StartBattle(3, 1, 2, battle);
        var receiver = scheduler.Receiver;
        var retry = Guid.NewGuid();
        Task<bool> transfer;
        try
        {
            await firstTick.Entered;
            var move = game.MoveToAsync(1);
            firstTick.Release();
            Assert.True(await move.WaitAsync(Limit));
            await secondTick.Entered;
            if (queued)
            {
                game.ReadLoad().Owner!.Post(beforeTurn);
                secondTick.Release();
                await beforeTurn.Entered;
                Assert.True(game.ReadLoad().Ready);
            }
            var router = scheduler.Router.Value;
            router.Post(beforeDelivery);
            await beforeDelivery.Entered;
            Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(3, 2, 0, Guid.NewGuid(),
                [Second, BattleOrder.RotateClockwise(2, 20)]));
            transfer = game.MoveToAsync(2);
            Assert.False(await game.MoveToAsync(0).WaitAsync(Limit));
            beforeDelivery.Release();
            await Fence(router);
            Assert.Equal(ReplyReceipt.RetryLater, receiver.Receive(3, 1, 0, retry, [First]));
            var neighbour = scheduler.StartBattle(4, 1, 2, BattleSchedulerTests.CreateBattle(collide: true), 2);
            await neighbour.Completion.WaitAsync(Limit);
            Assert.False(transfer.IsCompleted);
            Assert.Empty(execution);
        }
        finally
        {
            firstTick.Release();
            secondTick.Release();
            beforeTurn.Release();
            beforeDelivery.Release();
        }
        Assert.True(await transfer.WaitAsync(Limit));
        Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(3, 1, 0, retry, [First]));
        Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(3, 1, 0, retry, [First]));
        Assert.Equal(0, (await sink.Next(3)).Step);
        var next = await sink.Next(3);
        Assert.Equal(new Vector2D(2, 1), next.Ships[0].Position);
        Assert.Equal(new (int?, BattleEventKind, string?)[]
        {
            (2, BattleEventKind.ShipPositionChanged, "Battle worker 2"),
            (2, BattleEventKind.ShipDirectionChanged, "Battle worker 2"),
            (1, BattleEventKind.ShipPositionChanged, "Battle worker 2")
        }, execution.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PacketsBeforeAndDuringHandoffDrainAtOneBoundaryEvenIfStopped(bool stop)
    {
        var sink = new Sink();
        using var scheduler = new BattleScheduler(2, sink, pendingPacketCapacity: 1);
        var battle = BattleSchedulerTests.CreateBattle();
        var tick = new BarrierCommand();
        var moves = new ConcurrentQueue<(int?, string?)>();
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.MeteoriteSpawned && battle.Step == 1)
                tick.Execute();
            if (e.Kind == BattleEventKind.ShipPositionChanged)
                moves.Enqueue((e.PlayerId, Thread.CurrentThread.Name));
        };
        var game = scheduler.StartBattle(2, 1, 2, battle);
        var id = Guid.NewGuid();
        Task<bool> transfer;
        try
        {
            await tick.Entered;
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 2, 0, id, [Second]));
            transfer = game.MoveToAsync(1);
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 1, 0, id, [First]));
            Assert.False(transfer.IsCompleted);
            if (stop)
                Assert.False(game.StopAsync().IsCompleted);
            Assert.Empty(moves);
        }
        finally
        {
            tick.Release();
        }
        Assert.Equal(!stop, await transfer.WaitAsync(Limit));
        Assert.Equal(0, (await sink.Next(2)).Step);
        if (stop)
            Assert.Equal(1, (await game.Completion.WaitAsync(Limit)).Step);
        else
            Assert.Equal(2, (await sink.Next(2)).Step);
        var worker = stop ? "Battle worker 0" : "Battle worker 1";
        Assert.Equal(new (int?, string?)[] { (2, worker), (1, worker) }, moves.ToArray());
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 1, 0, id, [First]));
    }

    [Fact]
    public async Task CancelledHandoffCannotStealAFollowingTransferAndRetiredTargetIsRechecked()
    {
        var sink = new Sink();
        using var scheduler = new BattleScheduler(3, sink);
        var (game, battle) = await Waiting(scheduler, sink, 3);
        var (other, _) = await Waiting(scheduler, sink, 4);
        var retiring = other.ReadLoad().Owner!;
        await other.StopAsync().WaitAsync(Limit);
        var hold = new BarrierCommand();
        var router = scheduler.Router.Value;
        Task<bool> next;
        var message = Guid.NewGuid();
        try
        {
            router.Post(hold);
            await hold.Entered;
            var cancelled = game.MoveToAsync(1);
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(3, 1, 0, message, [First]));
            Assert.True(await scheduler.RemoveWorkerAsync(1).WaitAsync(Limit));
            Assert.False(await cancelled.WaitAsync(Limit));
            Assert.Null(game.Forwarder);
            next = game.MoveToAsync(2);
            Assert.False(next.IsCompleted);
        }
        finally
        {
            hold.Release();
        }
        Assert.True(await next.WaitAsync(Limit));
        var owner = game.ReadLoad().Owner;
        // Model the target reference obtained before Draining, delivered after the availability check.
        Assert.False(await game.MoveToAsync(retiring).WaitAsync(Limit));
        Assert.Same(owner, game.ReadLoad().Owner);
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(3, 2, 0, message, []));
        Assert.Equal(new Vector2D(2, 1), (await sink.Next(3)).Ships[0].Position);
        await game.StopAsync().WaitAsync(Limit);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.ShipPositionChanged);
    }

    [Fact]
    public async Task HandoffWaitsForPublicationAndFaultRestoresScopeBeforeEitherAgentSeesTheResult()
    {
        const string key = "Collisions.Ship.ThreadProxy";
        var strategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
        {
            [key] = _ => new ActionCommand(() =>
            {
                Assert.Equal("Battle worker 1", Thread.CurrentThread.Name);
                Assert.NotNull(BattleScope.Current);
                throw new InvalidOperationException("collision failed");
            })
        };
        var battle = new Battle(new BattleConfig
        {
            ShipCollisionRuleKey = key,
            CollisionStrategies = strategies,
            InitialShips = [new(10, 1, new(3, 3), 0, 0), new(20, 2, new(3, 3), 0, 0)]
        });
        var saved = GameState.Create(6, 1, 2, battle, 2);
        var sink = new Sink();
        using var scheduler = new BattleScheduler(2, sink);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var game = scheduler.RestoreBattle(saved, strategies, async progress =>
        {
            var terminal = progress.EndReason.HasValue;
            (terminal ? closing : opening).SetResult();
            await (terminal ? allowClose : allowOpen).Task.WaitAsync(Limit);
            saved = progress.Apply(saved);
            return true;
        });
        var alice = scheduler.Receiver.GetBattleFinished(6, 1)!;
        var bob = scheduler.Receiver.GetBattleFinished(6, 2)!;
        game.Resume();
        try
        {
            await opening.Task.WaitAsync(Limit);
            var move = game.MoveToAsync(1);
            await Fence(game.ReadLoad().Owner!);
            Assert.False(move.IsCompleted);
            Assert.Null(scheduler.Receiver.GetOpenRequest(6, 1));
            allowOpen.SetResult();
            Assert.True(await move.WaitAsync(Limit));
            Assert.Equal(0, (await sink.Next(6)).Step);
            await closing.Task.WaitAsync(Limit);
            var scope = new TaskCompletionSource<BattleScope?>(TaskCreationOptions.RunContinuationsAsynchronously);
            game.ReadLoad().Owner!.Post(new ActionCommand(() => scope.SetResult(BattleScope.Current)));
            Assert.Null(await scope.Task.WaitAsync(Limit));
            Assert.False(game.Completion.IsCompleted);
            Assert.False(alice.IsCompleted);
            Assert.False(bob.IsCompleted);
        }
        finally
        {
            allowOpen.TrySetResult();
            allowClose.TrySetResult();
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => game.Completion.WaitAsync(Limit));
        Assert.Equal("collision failed", error.Message);
        saved.Validate(strategies);
        Assert.Equal(BattleEndReason.Faulted, saved.EndReason);
        foreach (var notice in await Task.WhenAll(alice, bob).WaitAsync(Limit))
            Assert.Equal(new BattleFinished(6, saved.CompletedStep, null, BattleEndReason.Faulted), notice);
    }

    [Fact]
    public async Task FrozenForwarderPreservesDurableSuffixAndDoesNotAcknowledgeFailedWrites()
    {
        var sink = new Sink();
        using var scheduler = new BattleScheduler(2, sink);
        var (original, _) = await Waiting(scheduler, sink, 8);
        await original.FreezeAsync().WaitAsync(Limit);
        var replay = original.CaptureState();
        scheduler.Relinquish(8, original);
        var game = scheduler.RestoreBattle(replay);
        Assert.True(await game.MoveToAsync(1).WaitAsync(Limit));
        var receiver = scheduler.Receiver;
        var disk = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var writes = 0;
        receiver.UseDurableAdmission((_, player, step, id, orders) =>
            game.ReceiveAtBoundaryAsync(player, step, id, orders, async progress =>
            {
                if (++writes == 1)
                {
                    saving.SetResult();
                    return await disk.Task.WaitAsync(Limit);
                }
                replay = progress.Apply(replay);
                replay.Validate();
                return true;
            }));
        var pending = receiver.ReceiveAsync(8, 2, 0, first, [Second]).AsTask();
        try
        {
            await saving.Task.WaitAsync(Limit);
            Assert.False(pending.IsCompleted);
            Assert.Empty(game.CaptureState().Accepted);
            var neighbour = scheduler.StartBattle(9, 1, 2, BattleSchedulerTests.CreateBattle(collide: true));
            await neighbour.Completion.WaitAsync(Limit);
        }
        finally
        {
            disk.TrySetResult(false);
        }
        Assert.Equal(ReplyReceipt.RetryLater, (await pending.WaitAsync(Limit)).Receipt);
        Assert.Empty(game.CaptureState().Incoming);
        Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(8, 2, 0, first, [Second])).Receipt);
        Assert.Equal(first, Assert.Single(replay.Incoming).MessageId);
        var router = scheduler.Router.Value;
        var barrier = new BarrierCommand();
        try
        {
            router.Post(barrier);
            await barrier.Entered;
            game.Resume();
            await game.FreezeAsync().WaitAsync(Limit);
            barrier.Release();
            await Fence(router);
            var paused = game.CaptureState();
            Assert.Equal(first, Assert.Single(paused.Incoming).MessageId);
            Assert.Empty(paused.Mailbox);
            Assert.True(paused.WaitRemaining <= replay.WaitRemaining);
        }
        finally
        {
            barrier.Release();
        }
        game.Resume();
        await Fence(router);
        await game.FreezeAsync().WaitAsync(Limit);
        Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(8, 1, 0, second, [First])).Receipt);
        Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(8, 2, 0, first, [Second])).Receipt);
        Assert.Equal(ReplyReceipt.MessageIdConflict, (await receiver.ReceiveAsync(8, 2, 0, first, [])).Receipt);
        Assert.Equal(3, writes);
        foreach (var state in new[] { replay, game.CaptureState() })
        {
            state.Validate();
            Assert.Equal(new[] { first, second }, state.Accepted.Select(p => p.MessageId));
            Assert.Equal(first, Assert.Single(state.Mailbox).MessageId);
            Assert.Equal(second, Assert.Single(state.Incoming).MessageId);
            Assert.Null(state.WaitRemaining);
            Assert.Equal(0, state.Cycle.RemainingTicks);
        }
        var stale = game.Forwarder!;
        scheduler.Relinquish(8, game);
        var restored = scheduler.RestoreBattle(replay);
        router.Post(stale);
        await Fence(router);
        Assert.Null(game.ReadLoad().Owner);
        Assert.Null(restored.Forwarder);
        Assert.Equal(ReplyReceipt.Accepted, receiver.Receive(8, 2, 0, first, [Second]));
        restored.Resume();
        var next = await sink.Next(8);
        Assert.Equal(10, next.Step);
        Assert.Equal(new Vector2D(2, 1), next.Ships[0].Position);
        Assert.Equal(new Vector2D(299, 300), next.Ships[1].Position);
        await restored.FreezeAsync().WaitAsync(Limit);
        Assert.Equal(new int?[] { 2, 1 }, restored.CaptureState().Battle.Events
            .Where(e => e.Kind == BattleEventKind.OrderReceived).Select(e => e.PlayerId));
    }

    private static async Task<(GameProxy Game, Battle Battle)> Waiting(BattleScheduler scheduler, Sink sink, int id)
    {
        var battle = BattleSchedulerTests.CreateBattle();
        var tenth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.MeteoriteSpawned && battle.Step == 10)
                tenth.SetResult();
        };
        var game = scheduler.StartBattle(id, 1, 2, battle);
        Assert.Equal(0, (await sink.Next(id)).Step);
        await tenth.Task.WaitAsync(Limit);
        await Fence(game.ReadLoad().Owner!);
        Assert.True(game.ReadLoad().Waiting);
        return (game, battle);
    }

    private static Task Fence(BattleDispatchThread thread)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        thread.Post(new ActionCommand(() => done.SetResult()));
        return done.Task.WaitAsync(Limit);
    }

    private sealed class BarrierCommand : ICommand
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Entered => entered.Task.WaitAsync(Limit);
        internal void Release() => release.TrySetResult();

        public void Execute()
        {
            entered.SetResult();
            release.Task.WaitAsync(Limit).GetAwaiter().GetResult();
        }
    }

    private sealed class Sink : IBattleSnapshotSink
    {
        private readonly ConcurrentDictionary<int, Channel<BattleSnapshot>> snapshots = new();
        private Channel<BattleSnapshot> For(int id) => snapshots.GetOrAdd(id, _ => Channel.CreateUnbounded<BattleSnapshot>());
        public void Enqueue(BattleSnapshotRequest request) => For(request.BattleId).Writer.TryWrite(request.Snapshot);
        internal Task<BattleSnapshot> Next(int id) => For(id).Reader.ReadAsync().AsTask().WaitAsync(Limit);
    }
}
