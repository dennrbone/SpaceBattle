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
        Assert.Equal(ReplyReceipt.MessageIdConflict, (await restored.ReceiveAtBoundaryAsync(1, 0,
            Guid.Empty, [], _ => throw new InvalidOperationException())).Receipt);
        var receipt = await restored.ReceiveAtBoundaryAsync(1, 0, id, [BattleOrder.Move(1, 10)], _ => Task.FromResult(true));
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

    [Fact]
    public async Task FailedWritesRetryTheSamePublicationUntilStorageRecovers()
    {
        var sink = new SnapshotQueue();
        using var scheduler = new BattleScheduler(1, sink);
        var state = GameState.Create(31, 1, 2, new Battle(10, 10), 2);
        var attempts = 0;
        var proxy = scheduler.RestoreBattle(state, null, progress =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new IOException("disk offline");
            state = progress.Apply(state);
            return Task.FromResult(true);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        proxy.Resume();
        var published = await sink.Messages.Reader.ReadAsync(timeout.Token);
        Assert.Equal(2, attempts);
        Assert.Same(state.OpenRequest, published);
        Assert.Equal(new[] { 0 }, state.Cycle.PublishedSteps);
        await proxy.FreezeAsync().WaitAsync(timeout.Token);
        scheduler.Relinquish(31, proxy);
    }

    [Fact]
    public async Task InvalidProgressStopsLocalExecutionWithoutPublishingOrHangingFreeze()
    {
        var sink = new SnapshotQueue();
        using var scheduler = new BattleScheduler(1, sink);
        var state = GameState.Create(31, 1, 2, new Battle(10, 10), 2);
        var proxy = scheduler.RestoreBattle(state, null, _ => throw new JsonException("private-payload"));
        var finish = scheduler.Receiver.GetBattleFinished(31, 1)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        proxy.Resume();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => proxy.Completion.WaitAsync(timeout.Token));
        Assert.Contains(nameof(JsonException), error.Message);
        Assert.DoesNotContain("private-payload", error.Message);
        Assert.Same(proxy.Completion, proxy.StopAsync());
        await proxy.FreezeAsync().WaitAsync(timeout.Token);
        Assert.Equal(error.Message, Assert.Throws<InvalidDataException>(proxy.CaptureState).Message);
        Assert.False(finish.IsCompleted);
        Assert.False(sink.Messages.Reader.TryRead(out _));
        scheduler.Relinquish(31, proxy);
    }

    [Fact]
    public async Task PublicationWaitsForDiskAndRetryWithoutOccupyingTheSharedWorker()
    {
        var sink = new SnapshotQueue();
        using var scheduler = new BattleScheduler(1, sink);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = GameState.Create(31, 1, 2, new Battle(10, 10), 2);
        var proxy = scheduler.RestoreBattle(state, null, Persist);
        Assert.Throws<InvalidOperationException>(() => scheduler.RestoreBattle(state));
        proxy.Resume();
        Task freeze;
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            Assert.Null(scheduler.Receiver.GetOpenRequest(31, 1));
            Assert.Throws<InvalidOperationException>(() => proxy.CaptureState());

            scheduler.StartBattle(32, 1, 2, new Battle(10, 10), workerIndex: 0);
            Assert.Equal(32, (await sink.Messages.Reader.ReadAsync(timeout.Token)).BattleId);
            freeze = proxy.FreezeAsync();
            Assert.False(freeze.IsCompleted);
        }
        finally
        {
            firstWrite.TrySetResult(false);
        }
        await freeze.WaitAsync(timeout.Token);
        var candidate = proxy.CaptureState();
        Assert.Equal(0, candidate.OpenRequest!.Snapshot.Step);
        Assert.Null(scheduler.Receiver.GetOpenRequest(31, 1));
        var receipt = await proxy.ReceiveAtBoundaryAsync(1, 0, Guid.NewGuid(), [], _ => throw new InvalidOperationException());
        Assert.Equal(ReplyReceipt.RetryLater, receipt.Receipt);

        proxy.CheckpointSaved(candidate);
        state = candidate;
        proxy.Resume();
        Assert.Equal(31, (await sink.Messages.Reader.ReadAsync(timeout.Token)).BattleId);
        state.Validate();
        await proxy.FreezeAsync().WaitAsync(timeout.Token);
        scheduler.Relinquish(31, proxy);
        Assert.Equal(ReplyReceipt.RetryLater, proxy.Receive(1, 0, Guid.NewGuid(), [], out _));
        Assert.Null(proxy.ReadLoad().Owner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.FreezeAsync());

        async Task<bool> Persist(BattleProgress progress)
        {
            if (entered.TrySetResult())
                return await firstWrite.Task;
            state = progress.Apply(state);
            return true;
        }
    }

    [Fact]
    public async Task ReplayingProgressRestoresVersionsPublishedAfterTheCheckpoint()
    {
        const string key = "IMovingObject.Velocity";
        var parent = new BattleScopeParent();
        parent.Update(new ScopeRegistration(key, "east", (_, _) => new Vector2D(1, 0)));
        var battle = new Battle(parent, new BattleConfig
        {
            InitialShips = [new(10, 1, new(1, 1), 0, 0), new(20, 2, new(8, 8), 0, 0)]
        });
        var saved = GameState.Create(36, 1, 2, battle, 2);
        var replay = saved;
        var sink = new SnapshotQueue();
        using var scheduler = new BattleScheduler(1, sink, scopeParent: parent);
        var proxy = scheduler.RestoreBattle(saved, null, Persist);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        proxy.Resume();
        var first = await sink.Messages.Reader.ReadAsync(timeout.Token);
        await proxy.FreezeAsync().WaitAsync(timeout.Token);
        parent.Update(new ScopeRegistration(key, "north", (_, _) => new Vector2D(0, 2)));
        Assert.Equal(ReplyReceipt.Accepted, (await proxy.ReceiveAtBoundaryAsync(1, first.Snapshot.Step,
            Guid.NewGuid(), [BattleOrder.Move(1, 10)], Persist)).Receipt);
        Assert.Equal(ReplyReceipt.Accepted, (await proxy.ReceiveAtBoundaryAsync(2, first.Snapshot.Step,
            Guid.NewGuid(), [], Persist)).Receipt);
        proxy.Resume();

        var next = await sink.Messages.Reader.ReadAsync(timeout.Token);
        await proxy.FreezeAsync().WaitAsync(timeout.Token);
        Assert.Equal(next.Snapshot.Step, replay.Battle.Step);
        Assert.Equal(new ScopeRegistrationVersion(key, "north"), Assert.Single(replay.Battle.Scope!.Shared));
        var restored = RoundTrip(replay).Restore(null, scopeParent: parent);
        Assert.Equal(new Vector2D(1, 3), restored.GetSnapshot().Ships[0].Position);
        Assert.Equal(new Vector2D(0, 2), restored.GetSnapshot().Ships[0].Velocity);
        Assert.Equal(new ScopeRegistrationVersion(key, "east"), Assert.Single(saved.Battle.Scope!.Shared));
        scheduler.Relinquish(36, proxy);

        Task<bool> Persist(BattleProgress progress)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(progress, GameState.Json);
            replay = JsonSerializer.Deserialize<BattleProgress>(bytes, GameState.Json)!.Apply(replay);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task FaultNotificationIsCommittedWithItsLastCompletedStep()
    {
        const string key = "Collisions.Ship.Failed.v1";
        var catalog = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
        {
            [key] = _ => new ActionCommand(() => throw new InvalidOperationException("collision failed"))
        };
        var battle = new Battle(new BattleConfig
        {
            ShipCollisionRuleKey = key,
            CollisionStrategies = catalog,
            InitialShips = [new(10, 1, new(3, 3), 0, 0), new(20, 2, new(3, 3), 0, 0)]
        });
        var state = GameState.Create(33, 1, 2, battle, 2);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scheduler = new BattleScheduler(1, new SnapshotQueue());
        var proxy = scheduler.RestoreBattle(state, catalog, Persist);
        var finished = scheduler.Receiver.GetBattleFinished(33, 1)!;
        proxy.Resume();
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(finished.IsCompleted);
        }
        finally
        {
            disk.TrySetResult();
        }
        var notice = await finished.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BattleEndReason.Faulted, notice.Reason);
        Assert.Equal(0, notice.Step);
        Assert.Null(notice.Snapshot);
        Assert.Equal("collision failed", (await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.Completion)).Message);
        state.Validate(catalog);
        Assert.Equal(1, state.Battle.Step);
        Assert.Equal(0, state.CompletedStep);
        Assert.Throws<InvalidOperationException>(() => scheduler.RestoreBattle(state, catalog));

        async Task<bool> Persist(BattleProgress progress)
        {
            if (progress.EndReason == BattleEndReason.Faulted)
            {
                blocked.TrySetResult();
                await disk.Task;
            }
            state = progress.Apply(state);
            return true;
        }
    }

    [Fact]
    public async Task FreezingAtAnExpiredDeadlineClosesThePublishedRequest()
    {
        var clock = new FrozenClock();
        var sink = new SnapshotQueue();
        using var scheduler = new BattleScheduler(1, sink, TimeSpan.FromSeconds(5), clock);
        var proxy = scheduler.StartBattle(34, 1, 2, new Battle(10, 10));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sink.Messages.Reader.ReadAsync(timeout.Token);
        Assert.True(SpinWait.SpinUntil(() => scheduler.GetWorkerLoads()[0].WaitingBattles == 1, TimeSpan.FromSeconds(5)));
        clock.Elapsed = TimeSpan.FromSeconds(5);
        var end = scheduler.Receiver.GetBattleFinished(34, 1)!;
        await proxy.FreezeAsync().WaitAsync(timeout.Token);
        var state = proxy.CaptureState();
        Assert.Equal(BattleEndReason.ReplyTimeout, state.EndReason);
        Assert.Null(state.OpenRequest);
        Assert.Null(state.WaitRemaining);
        state.Validate();
        proxy.Resume();
        Assert.Equal(BattleEndReason.ReplyTimeout, (await end.WaitAsync(timeout.Token)).Reason);
        Assert.Same(proxy.Completion, proxy.StopAsync());
    }

    [Fact]
    public async Task NaturalResultIsHeldUntilItsDurableRecordIsWritten()
    {
        var battle = new Battle(new BattleConfig
        {
            InitialShips = [new(1, 1, new(3, 3), 0, 0), new(2, 2, new(3, 3), 0, 0)]
        });
        var state = GameState.Create(36, 1, 2, battle, 2);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scheduler = new BattleScheduler(1, new SnapshotQueue());
        var proxy = scheduler.RestoreBattle(state, null, Persist);
        var finished = scheduler.Receiver.GetBattleFinished(36, 1)!;
        proxy.Resume();
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(finished.IsCompleted);
        }
        finally
        {
            disk.TrySetResult();
        }
        var notice = await finished.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BattleEndReason.Natural, notice.Reason);
        Assert.Equal(BattleStatus.Draw, notice.Snapshot!.Status);
        Assert.Equal(1, notice.Step);
        Assert.Equal(notice.Step, state.CompletedStep);
        Assert.Null(state.OpenRequest);
        state.Validate();

        async Task<bool> Persist(BattleProgress progress)
        {
            if (progress.EndReason == BattleEndReason.Natural)
            {
                blocked.TrySetResult();
                await disk.Task;
            }
            state = progress.Apply(state);
            return true;
        }
    }

    [Fact]
    public async Task DisposingDurableSchedulerDoesNotRunOrdersOrWaitForDiskToRecover()
    {
        using var scheduler = new BattleScheduler(1, new SnapshotQueue());
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = scheduler.RestoreBattle(GameState.Create(35, 1, 2, new Battle(10, 10), 2), null, _ =>
        {
            failed.TrySetResult();
            return Task.FromResult(false);
        });
        proxy.Resume();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Run(scheduler.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(scheduler.Receiver.IsParticipant(35, 1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => proxy.StopAsync());
    }

    [Fact]
    public async Task FaultDuringAnUnmanagedQuantumWakesThePendingFreeze()
    {
        using var exit = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var battle = new Battle(new BattleConfig
        {
            MeteoriteSpawnPeriod = 1, MeteoriteSpawns = [new(new(3, 3), 0)]
        });
        battle.EventRecorded += entry =>
        {
            if (entry.Kind == BattleEventKind.MeteoriteSpawned)
            {
                entered.Set();
                exit.Wait(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("The legacy battle failed.");
            }
        };
        using var scheduler = new BattleScheduler(1, new SnapshotQueue());
        var proxy = scheduler.StartBattle(40, 1, 2, battle);
        Task freeze;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            freeze = proxy.FreezeAsync();
            Assert.False(freeze.IsCompleted);
        }
        finally
        {
            exit.Set();
        }
        await freeze.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("The legacy battle failed.", (await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.Completion)).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.FreezeAsync());
    }

    [Fact]
    public void RefuelRuleIsCapturedInSnapshotOptionalForLegacyRestoreAndOrderMacrosResolveViaIoc()
    {
        // Default battle captures Refuel rule alongside other rules.
        var defaultBattle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            RefuelEnabled = true,
            MaxFuelTransfer = 3,
            InitialShips =
            [
                new(10, 1, new(1, 1), 0, Fuel: 1),
                new(11, 1, new(2, 1), 0, Fuel: 5, IsTanker: true),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });
        var defaultCaptured = RoundTrip(GameState.Create(1, 1, 2, defaultBattle, 2));
        Assert.Equal("""["Commands.TransferFuel"]""", defaultCaptured.Battle.Config.RuleConfigs!["Refuel"]);

        // Custom Refuel rule (requiring fuel >= 2 before refueling) survives Capture -> JSON -> Restore.
        var customConfig = new BattleConfig
        {
            Width = 10,
            Height = 10,
            MovementFuelCost = 2,
            RefuelEnabled = true,
            MaxFuelTransfer = 3,
            RuleConfigs = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Refuel"] = """["Commands.CheckFuel","Commands.TransferFuel"]"""
            },
            InitialShips =
            [
                new(10, 1, new(1, 1), 0, Fuel: 1),
                new(11, 1, new(2, 1), 0, Fuel: 5, IsTanker: true),
                new(12, 1, new(3, 1), 0, Fuel: 2),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        };
        var customState = RoundTrip(GameState.Create(2, 1, 2, new Battle(customConfig), 2));
        Assert.Equal("""["Commands.CheckFuel","Commands.TransferFuel"]""", customState.Battle.Config.RuleConfigs!["Refuel"]);

        var restoredCustom = customState.Restore(null);
        restoredCustom.Submit(BattleOrder.Refuel(1, 10, 11, 2)); // ship 10 has Fuel 1 < 2 -> rejected by CheckFuel
        Assert.Equal(OrderResult.InsufficientFuel, restoredCustom.ProcessNextCommand()!.Value.Result);
        restoredCustom.Submit(BattleOrder.Refuel(1, 12, 11, 2)); // ship 12 has Fuel 2 >= 2 -> succeeds
        Assert.Equal(OrderResult.Executed, restoredCustom.ProcessNextCommand()!.Value.Result);
        Assert.Equal(4, restoredCustom.GetSnapshot().Ships.Single(s => s.ShipId == 12).Fuel);

        // Legacy snapshot without "Refuel" in RuleConfigs remains valid and restores with default Refuel behavior.
        var legacyRules = new Dictionary<string, string>(defaultCaptured.Battle.Config.RuleConfigs!, StringComparer.Ordinal);
        Assert.True(legacyRules.Remove("Refuel"));
        var legacyState = RoundTrip(defaultCaptured with
        {
            Battle = defaultCaptured.Battle with
            {
                Config = defaultCaptured.Battle.Config with { RuleConfigs = legacyRules }
            }
        });
        legacyState.Validate();
        var restoredLegacy = legacyState.Restore(null);
        restoredLegacy.Submit(BattleOrder.Refuel(1, 10, 11, 2));
        Assert.Equal(OrderResult.Executed, restoredLegacy.ProcessNextCommand()!.Value.Result);
        Assert.Equal(3, restoredLegacy.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);

        // Orders.<Kind>.Macro resolves through IoC Scope without a hardcoded order-kind switch.
        var macroInvoked = false;
        var iocBattle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            InitialShips =
            [
                new(10, 1, new(1, 1), 0, Fuel: 5),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });
        iocBattle.Scope.Register("Orders.Move.Macro", (active, args) =>
        {
            macroInvoked = true;
            return active.Resolve<ICommand>("Movement", ((Ship)args[1]).Item);
        });
        iocBattle.Submit(BattleOrder.Move(1, 10));
        Assert.True(macroInvoked);
        Assert.Equal(OrderResult.Executed, iocBattle.ProcessNextCommand()!.Value.Result);
        Assert.Equal(new Vector2D(2, 1), iocBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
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
