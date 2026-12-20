using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class GameTransactionTests
{
    [Fact]
    public void CommitsChangesRecordsChangeLogAndPublishesCallbacksOnlyAfterCommit()
    {
        var manager = new GameTransactionManager();
        var shipItem = new GameItem("Ship:10");
        shipItem.SetValue("Position", new Vector2D(1, 1));
        shipItem.SetValue("Fuel", 10);
        var anonymousItem = new GameItem();
        anonymousItem.SetValue("Shield", 1);
        var customItem = new CustomGameItem(new Dictionary<string, object>(StringComparer.Ordinal) { ["Charge"] = 5 });

        var logEvents = new List<string>();
        using (var tx = manager.BeginTransaction())
        {
            Assert.Null(tx.Parent);
            Assert.Equal(GameTransactionState.Active, tx.State);

            var bufferedShip = tx.Enlist(shipItem);
            var bufferedAnon = new BufferedGameItem(anonymousItem, tx);
            var bufferedCustom = tx.Enlist(customItem);

            bufferedShip.SetValue("Fuel", 8);
            bufferedShip.SetValue("Fuel", 6);
            bufferedShip.SetValue("Position", new Vector2D(2, 1));
            bufferedAnon.SetValue("Shield", 3);
            bufferedCustom.SetValue("Charge", 9);

            Assert.Equal(6, bufferedShip.GetValue("Fuel"));
            Assert.Equal(new Vector2D(2, 1), bufferedShip.GetValue("Position"));
            Assert.Equal(3, bufferedAnon.GetValue("Shield"));
            Assert.Equal(9, bufferedCustom.GetValue("Charge"));

            // Underlying objects remain untouched until commit.
            Assert.Equal(10, shipItem.GetValue("Fuel"));
            Assert.Equal(new Vector2D(1, 1), shipItem.GetValue("Position"));
            Assert.Equal(1, anonymousItem.GetValue("Shield"));
            Assert.Equal(5, customItem.GetValue("Charge"));
            Assert.Equal(0, customItem.WriteCount);
            Assert.Empty(manager.ChangeLog.Entries);
            Assert.Equal(5, tx.Changes.Count);

            tx.OnCommit(() =>
            {
                Assert.Equal(GameTransactionState.Committed, tx.State);
                Assert.Equal(6, shipItem.GetValue("Fuel"));
                Assert.Equal(new Vector2D(2, 1), shipItem.GetValue("Position"));
                Assert.Equal(5, manager.ChangeLog.Entries.Count);
                logEvents.Add("committed");
            });

            Assert.Empty(logEvents);
            tx.Commit();
            Assert.Equal(["committed"], logEvents);
            Assert.Equal(GameTransactionState.Committed, tx.State);
        }

        Assert.Equal(6, shipItem.GetValue("Fuel"));
        Assert.Equal(new Vector2D(2, 1), shipItem.GetValue("Position"));
        Assert.Equal(3, anonymousItem.GetValue("Shield"));
        Assert.Equal(9, customItem.GetValue("Charge"));
        Assert.Equal(1, customItem.WriteCount);

        var anonId = manager.GetObjectId(anonymousItem);
        var customId = manager.GetObjectId(customItem);
        Assert.Equal("Ship:10", manager.GetObjectId(shipItem));
        Assert.Equal(anonId, manager.GetObjectId(anonymousItem));
        Assert.NotEqual(anonId, customId);

        var entries = manager.ChangeLog.GetTransactionChanges(1);
        Assert.Equal(5, entries.Count);
        Assert.Equal((1L, "Ship:10", "Fuel", (object)8), (entries[0].TransactionId, entries[0].ObjectId, entries[0].PropertyKey, entries[0].NewValue));
        Assert.Equal(new GameTransactionChange(1, "Ship:10", "Fuel", 6), entries[1]);
        Assert.Equal(new GameTransactionChange(1, "Ship:10", "Position", new Vector2D(2, 1)), entries[2]);
        Assert.Equal(new GameTransactionChange(1, anonId, "Shield", 3), entries[3]);
        Assert.Equal(new GameTransactionChange(1, customId, "Charge", 9), entries[4]);
    }

    [Fact]
    public void RollsBackChangesAndDiscardsCallbacksOnExplicitRollbackOrDispose()
    {
        var manager = new GameTransactionManager();
        var item = new CustomGameItem(new Dictionary<string, object>(StringComparer.Ordinal) { ["Fuel"] = 10 });
        var published = false;

        using (var tx = manager.BeginTransaction())
        {
            var buffered = tx.Enlist(item);
            buffered.SetValue("Fuel", 2);
            tx.OnCommit(() => published = true);
            tx.Rollback();
            Assert.Equal(GameTransactionState.RolledBack, tx.State);
            Assert.Empty(tx.Changes);
        }

        using (var autoRollback = manager.BeginTransaction())
        {
            autoRollback.Enlist(item).SetValue("Fuel", 4);
            autoRollback.OnCommit(() => published = true);
        }

        Assert.Equal(10, item.GetValue("Fuel"));
        Assert.Equal(0, item.WriteCount);
        Assert.False(published);
        Assert.Empty(manager.ChangeLog.Entries);
    }

    [Fact]
    public void IsolatesUncommittedChangesBetweenIndependentTransactions()
    {
        var manager = new GameTransactionManager();
        var item = new GameItem("Ship:1");
        item.SetValue("Fuel", 10);
        item.SetValue("Position", new Vector2D(0, 0));

        using var tx1 = manager.BeginTransaction();
        using var tx2 = manager.BeginTransaction();
        var view1 = tx1.Enlist(item);
        var view2 = tx2.Enlist(item);

        view1.SetValue("Fuel", 25);
        view1.SetValue("Position", new Vector2D(3, 4));
        Assert.Equal(25, view1.GetValue("Fuel"));
        Assert.Equal(new Vector2D(3, 4), view1.GetValue("Position"));

        // Neither tx2 nor the underlying object sees tx1's uncommitted changes.
        Assert.Equal(10, view2.GetValue("Fuel"));
        Assert.Equal(new Vector2D(0, 0), view2.GetValue("Position"));
        Assert.Equal(10, item.GetValue("Fuel"));
        Assert.Equal(new Vector2D(0, 0), item.GetValue("Position"));

        // tx2 makes its own change; tx1 does not see it.
        view2.SetValue("Fuel", 40);
        Assert.Equal(40, view2.GetValue("Fuel"));
        Assert.Equal(25, view1.GetValue("Fuel"));

        // Committing tx1 applies tx1's changes; tx2 still sees its own Fuel write and committed Position.
        tx1.Commit();
        Assert.Equal(25, item.GetValue("Fuel"));
        Assert.Equal(new Vector2D(3, 4), item.GetValue("Position"));
        Assert.Equal(40, view2.GetValue("Fuel"));
        Assert.Equal(new Vector2D(3, 4), view2.GetValue("Position"));

        tx2.Rollback();
        Assert.Equal(25, item.GetValue("Fuel"));
    }

    [Fact]
    public void SupportsNestedTransactionsWithPartialRollbackAndFullParentRollback()
    {
        var manager = new GameTransactionManager();
        var item = new GameItem("Ship:7");
        item.SetValue("Fuel", 10);
        item.SetValue("Ammo", 2);

        var published = new List<string>();
        using (var outer = manager.BeginTransaction())
        {
            var outerView = outer.Enlist(item);
            outerView.SetValue("Fuel", 15);
            outer.OnCommit(() => published.Add("outer"));

            // First nested transaction fails and rolls back without losing outer's changes.
            using (var failedNested = outer.BeginNested())
            {
                Assert.Same(outer, failedNested.Parent);
                var nestedView = failedNested.Enlist(outerView);
                Assert.Equal(15, nestedView.GetValue("Fuel"));
                nestedView.SetValue("Fuel", 99);
                nestedView.SetValue("Ammo", 0);
                failedNested.OnCommit(() => published.Add("failed-nested"));

                Assert.Equal(99, nestedView.GetValue("Fuel"));
                Assert.Equal(15, outerView.GetValue("Fuel"));
                failedNested.Rollback();
            }

            Assert.Equal(15, outerView.GetValue("Fuel"));
            Assert.Equal(2, outerView.GetValue("Ammo"));

            // Second nested transaction commits into outer, not yet into target or ChangeLog.
            using (var succeededNested = outer.BeginNested())
            {
                var nestedView = succeededNested.Enlist(item);
                nestedView.SetValue("Ammo", 5);
                succeededNested.OnCommit(() => published.Add("nested"));
                succeededNested.Commit();
            }

            Assert.Equal(5, outerView.GetValue("Ammo"));
            Assert.Equal(10, item.GetValue("Fuel"));
            Assert.Equal(2, item.GetValue("Ammo"));
            Assert.Empty(published);
            Assert.Empty(manager.ChangeLog.Entries);

            outer.Commit();
        }

        Assert.Equal(15, item.GetValue("Fuel"));
        Assert.Equal(5, item.GetValue("Ammo"));
        Assert.Equal(["outer", "nested"], published);
        Assert.Equal(2, manager.ChangeLog.Entries.Count);

        // Now verify that rolling back outer also rolls back a previously committed nested transaction.
        var publishedOnAbort = false;
        using (var outerAbort = manager.BeginTransaction())
        {
            using (var committedChild = outerAbort.BeginNested())
            {
                committedChild.Enlist(item).SetValue("Fuel", 100);
                committedChild.OnCommit(() => publishedOnAbort = true);
                committedChild.Commit();
            }

            Assert.Equal(100, outerAbort.Enlist(item).GetValue("Fuel"));
            Assert.Equal(15, item.GetValue("Fuel"));
            outerAbort.Rollback();
        }

        Assert.Equal(15, item.GetValue("Fuel"));
        Assert.False(publishedOnAbort);
        Assert.Equal(2, manager.ChangeLog.Entries.Count);
    }

    [Fact]
    public void SupportsNestedMacroCommandsWithRollbackAndSuccess()
    {
        var item = new GameItem("Ship:42");
        item.SetValue("Fuel", 10);
        item.SetValue("Position", new Vector2D(0, 0));

        var failure = new InvalidOperationException("Outer tail failed.");
        var failingOuter = new MacroCommand(item, outerTarget =>
        [
            new ActionCommand(() => outerTarget.SetValue("Fuel", 8)),
            new MacroCommand(outerTarget, innerTarget =>
            [
                new ActionCommand(() =>
                {
                    Assert.Equal(8, innerTarget.GetValue("Fuel"));
                    innerTarget.SetValue("Position", new Vector2D(2, 0));
                })
            ]),
            new ActionCommand(() =>
            {
                Assert.Equal(new Vector2D(2, 0), outerTarget.GetValue("Position"));
                Assert.Equal(new Vector2D(0, 0), item.GetValue("Position"));
                throw failure;
            })
        ]);

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(failingOuter.Execute));
        Assert.Equal(10, item.GetValue("Fuel"));
        Assert.Equal(new Vector2D(0, 0), item.GetValue("Position"));

        // Nested MacroCommand inside BattleScope.Current succeeds and logs both transactions.
        var scope = new BattleScope(new Battlefield(6, 6), movementFuelCost: 2);
        var ship = new Ship(scope, 42, 1, new(1, 1), new(1, 0), 5);
        var outerSuccess = new MacroCommand(ship.Item, outerTarget =>
        [
            new ActionCommand(() => outerTarget.SetValue("Fuel", 7)),
            scope.Resolve<ICommand>("Movement", ship.Item),
            new ActionCommand(() =>
            {
                Assert.Equal(5, outerTarget.GetValue("Fuel"));
                Assert.Equal(new Vector2D(2, 1), outerTarget.GetValue("Position"));
                Assert.Equal(5, ship.Fuel);
                Assert.Equal(new Vector2D(1, 1), ship.Position);
            })
        ]);

        new InSeparateScopeCommand(scope, outerSuccess).Execute();
        Assert.Equal(5, ship.Fuel);
        Assert.Equal(new Vector2D(2, 1), ship.Position);
        Assert.Equal(3, scope.Transactions.ChangeLog.Entries.Count);
        Assert.All(scope.Transactions.ChangeLog.Entries, entry => Assert.Equal("Ship:42", entry.ObjectId));
        Assert.Equal(2, scope.Transactions.ChangeLog.Entries.Select(entry => entry.TransactionId).Distinct().Count());
    }

    [Fact]
    public void RefuelRunsAsASingleMultiObjectTransactionAndRollsBackBothShipsOnFailure()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 1),
                new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 6, IsTanker: true)
            ]
        });

        var published = new List<BattleEvent>();
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.FuelTransferred)
            {
                var snapshot = battle.GetSnapshot();
                Assert.Equal(4, snapshot.Ships.Single(s => s.ShipId == 10).Fuel);
                Assert.Equal(3, snapshot.Ships.Single(s => s.ShipId == 11).Fuel);
                Assert.Equal(2, battle.Transactions.ChangeLog.Entries.Count);
                published.Add(e);
            }
        };

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 3));
        var outcome = battle.ProcessNextCommand()!.Value;
        Assert.True(outcome.Succeeded);
        Assert.Single(published);

        var entries = battle.Transactions.ChangeLog.Entries;
        Assert.Equal(2, entries.Count);
        Assert.Equal(entries[0].TransactionId, entries[1].TransactionId);
        Assert.Equal(new GameTransactionChange(entries[0].TransactionId, "Ship:11", "Fuel", 3), entries[0]);
        Assert.Equal(new GameTransactionChange(entries[0].TransactionId, "Ship:10", "Fuel", 4), entries[1]);

        // Now verify atomic rollback of BOTH tanker and receiver when a later command in Refuel fails.
        var failingBattle = new Battle(
            new BattleConfig
            {
                Width = 6,
                Height = 6,
                RefuelEnabled = true,
                MaxFuelTransfer = 5,
                RuleConfigs = new Dictionary<string, string>
                {
                    ["Refuel"] = """["Commands.TransferFuel", "Commands.FailAfterTransfer"]"""
                },
                InitialShips =
                [
                    new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 1),
                    new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 6, IsTanker: true)
                ]
            },
            scope => scope.RegisterCommand("Commands.FailAfterTransfer", (_, args) => new ActionCommand(() =>
            {
                var receiver = (IGameItem)args[0];
                var tanker = (IGameItem)args[1];
                Assert.Equal(4, receiver.GetValue("Fuel"));
                Assert.Equal(3, tanker.GetValue("Fuel"));
                throw new InsufficientFuelException();
            }), ["Refuel"], [], [typeof(IGameItem), typeof(IGameItem), typeof(FuelTransferRequest)]));

        var failedPublished = new List<BattleEvent>();
        failingBattle.EventRecorded += failedPublished.Add;

        failingBattle.Submit(BattleOrder.Refuel(1, 10, 11, 3));
        var rejected = failingBattle.ProcessNextCommand()!.Value;
        Assert.False(rejected.Succeeded);
        Assert.Equal(OrderResult.InsufficientFuel, rejected.Result);

        var snapshotAfterRollback = failingBattle.GetSnapshot();
        Assert.Equal(1, snapshotAfterRollback.Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(6, snapshotAfterRollback.Ships.Single(s => s.ShipId == 11).Fuel);
        Assert.Empty(failingBattle.Transactions.ChangeLog.Entries);
        Assert.DoesNotContain(failedPublished, e => e.Kind == BattleEventKind.FuelTransferred);
    }

    [Fact]
    public void CompositeBattleTransactionCommitsOrRollsBackOrdersAndDefersEventsUntilCommit()
    {
        var config = new BattleConfig
        {
            Width = 6,
            Height = 6,
            MovementFuelCost = 2,
            RocketAmmoCost = 1,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 0, Rockets: 2),
                new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(20, 2, new(5, 5), Math.PI, Fuel: 5)
            ]
        };

        var battle = new Battle(config);
        var ship10 = battle.GetSnapshot().Ships.Single(s => s.ShipId == 10);
        Assert.Equal(0, ship10.Fuel);

        var observedDuringTx = new List<BattleEventKind>();
        battle.EventRecorded += e => observedDuringTx.Add(e.Kind);

        // Execute Refuel + Move + RotateClockwise + RotateCounterClockwise + Fire in a single outer transaction.
        battle.Submit(BattleOrder.Refuel(1, 10, 11, 3));
        battle.Submit(BattleOrder.Move(1, 10));
        battle.Submit(BattleOrder.RotateClockwise(1, 10));
        battle.Submit(BattleOrder.RotateCounterClockwise(1, 10));
        battle.Submit(BattleOrder.Fire(1, 10));
        observedDuringTx.Clear();

        battle.Transactions.Execute(_ =>
        {
            Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
            Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
            Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
            Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
            Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);

            // Nothing committed or published yet while outer transaction is open!
            Assert.Empty(observedDuringTx);
            var uncommittedSnapshot = battle.GetSnapshot();
            Assert.Equal(0, uncommittedSnapshot.Ships.Single(s => s.ShipId == 10).Fuel);
            Assert.Equal(new Vector2D(1, 1), uncommittedSnapshot.Ships.Single(s => s.ShipId == 10).Position);
            Assert.Equal(2, uncommittedSnapshot.Ships.Single(s => s.ShipId == 10).Rockets);
            Assert.Equal(5, uncommittedSnapshot.Ships.Single(s => s.ShipId == 11).Fuel);
            Assert.Empty(uncommittedSnapshot.Rockets);
            Assert.Empty(battle.Transactions.ChangeLog.Entries);
        });

        Assert.Equal(
            [
                BattleEventKind.FuelTransferred,
                BattleEventKind.ShipPositionChanged,
                BattleEventKind.ShipDirectionChanged,
                BattleEventKind.ShipDirectionChanged,
                BattleEventKind.RocketFired
            ],
            observedDuringTx);

        var committedSnapshot = battle.GetSnapshot();
        Assert.Equal(1, committedSnapshot.Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(new Vector2D(2, 1), committedSnapshot.Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(1, committedSnapshot.Ships.Single(s => s.ShipId == 10).Rockets);
        Assert.Equal(2, committedSnapshot.Ships.Single(s => s.ShipId == 11).Fuel);
        var rocket = Assert.Single(committedSnapshot.Rockets);
        Assert.Equal(new Vector2D(2, 1), rocket.Position);
        Assert.NotEmpty(battle.Transactions.ChangeLog.Entries);

        // Now run a composite transaction that fails at the end and verify full rollback with zero events published.
        var abortBattle = new Battle(config);
        var abortEvents = new List<BattleEventKind>();
        abortBattle.EventRecorded += e => abortEvents.Add(e.Kind);
        abortBattle.Submit(BattleOrder.Refuel(1, 10, 11, 3));
        abortBattle.Submit(BattleOrder.Move(1, 10));
        abortBattle.Submit(BattleOrder.Fire(1, 10));
        abortEvents.Clear();

        var abortError = new InvalidOperationException("Abort composite transaction.");
        Assert.Same(abortError, Assert.Throws<InvalidOperationException>(() =>
            abortBattle.Transactions.Execute(new ActionCommand(() =>
            {
                Assert.True(abortBattle.ProcessNextCommand()!.Value.Succeeded);
                Assert.True(abortBattle.ProcessNextCommand()!.Value.Succeeded);
                Assert.True(abortBattle.ProcessNextCommand()!.Value.Succeeded);
                throw abortError;
            }))));

        Assert.Empty(abortEvents);
        Assert.Empty(abortBattle.Transactions.ChangeLog.Entries);
        var rolledBackSnapshot = abortBattle.GetSnapshot();
        Assert.Equal(0, rolledBackSnapshot.Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(new Vector2D(1, 1), rolledBackSnapshot.Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(2, rolledBackSnapshot.Ships.Single(s => s.ShipId == 10).Rockets);
        Assert.Equal(5, rolledBackSnapshot.Ships.Single(s => s.ShipId == 11).Fuel);
        Assert.Empty(rolledBackSnapshot.Rockets);
    }

    [Fact]
    public async Task IsolatesTransactionsAndChangeLogsAcrossDifferentBattlesIncludingConcurrentExecution()
    {
        var battle1 = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            MovementFuelCost = 1,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 5),
                new ShipSpawn(20, 2, new(4, 4), Math.PI, Fuel: 5)
            ]
        });
        var battle2 = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            MovementFuelCost = 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 5),
                new ShipSpawn(20, 2, new(4, 4), Math.PI, Fuel: 5)
            ]
        });

        Assert.NotSame(battle1.Transactions, battle2.Transactions);
        Assert.Same(battle1.Transactions, battle1.Scope.Resolve<GameTransactionManager>("TransactionManager"));
        Assert.Same(battle2.Transactions, battle2.Scope.Resolve<GameTransactionManager>("TransactionManager"));

        // An open transaction in battle1 does not affect battle2.
        battle1.Submit(BattleOrder.Move(1, 10));
        battle2.Submit(BattleOrder.Move(1, 10));

        var rollbackError = new InvalidOperationException("Rollback battle 1.");
        Assert.Same(rollbackError, Assert.Throws<InvalidOperationException>(() =>
            battle1.Transactions.Execute(_ =>
            {
                Assert.True(battle1.ProcessNextCommand()!.Value.Succeeded);
                Assert.True(battle2.ProcessNextCommand()!.Value.Succeeded);
                Assert.NotEmpty(battle2.Transactions.ChangeLog.Entries);
                Assert.Empty(battle1.Transactions.ChangeLog.Entries);
                throw rollbackError;
            })));

        Assert.Equal(new Vector2D(1, 1), battle1.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(5, battle1.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Empty(battle1.Transactions.ChangeLog.Entries);

        Assert.Equal(new Vector2D(2, 1), battle2.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(3, battle2.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(2, battle2.Transactions.ChangeLog.Entries.Count);

        // Concurrent battles in BattleScheduler keep completely isolated transaction managers and logs.
        var scheduled1 = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 2),
                new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 10, IsTanker: true),
                new ShipSpawn(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });
        var scheduled2 = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 1),
                new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 10, IsTanker: true),
                new ShipSpawn(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });

        var snapshots = new QueueSnapshotSink();
        using var scheduler = new BattleScheduler(2, snapshots);
        var proxy1 = scheduler.StartBattle(1, 1, 2, scheduled1, workerIndex: 0);
        var proxy2 = scheduler.StartBattle(2, 1, 2, scheduled2, workerIndex: 1);

        await snapshots.WaitForStepAsync(1, 0);
        await snapshots.WaitForStepAsync(2, 0);

        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, Guid.NewGuid(), [BattleOrder.Refuel(1, 10, 11, 4)]));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 2, 0, Guid.NewGuid(), [BattleOrder.Move(2, 20)]));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 1, 0, Guid.NewGuid(), [BattleOrder.Refuel(1, 10, 11, 2)]));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 2, 0, Guid.NewGuid(), [BattleOrder.RotateClockwise(2, 20)]));

        var final1 = await proxy1.StopAsync();
        var final2 = await proxy2.StopAsync();

        Assert.Equal(6, final1.Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(6, final1.Ships.Single(s => s.ShipId == 11).Fuel);
        Assert.Equal(3, final2.Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(8, final2.Ships.Single(s => s.ShipId == 11).Fuel);
        Assert.Equal(3, scheduled1.Transactions.ChangeLog.Entries.Count);
        Assert.Equal(4, scheduled2.Transactions.ChangeLog.Entries.Count);
    }

    [Fact]
    public void ValidatesTransactionGuardsAndMacroCommandContracts()
    {
        var manager = new GameTransactionManager();
        var otherManager = new GameTransactionManager();
        var item1 = new GameItem("Item:A");
        item1.SetValue("Fuel", 5);
        var item2 = new GameItem("Item:B");
        item2.SetValue("Fuel", 3);

        // Null / empty constructor arguments
        Assert.Throws<ArgumentNullException>(() => new BufferedGameItem(null!, manager.BeginTransaction()));
        Assert.Throws<ArgumentNullException>(() => new BufferedGameItem(item1, null!));
        Assert.Throws<ArgumentNullException>(() => new MacroCommand((IReadOnlyList<IGameItem>)null!, _ => []));
        Assert.Throws<ArgumentNullException>(() => new MacroCommand([item1], null!));
        Assert.Throws<ArgumentException>(() => new MacroCommand([], _ => []));
        Assert.Throws<ArgumentNullException>(() => new MacroCommand([null!], _ => []));
        Assert.Throws<ArgumentNullException>(() => manager.Execute((Action<GameTransaction>)null!));
        Assert.Throws<ArgumentNullException>(() => manager.Execute((ICommand)null!));

        // Unbound BufferedGameItem throws on GetValue and SetValue
        var unbound = new BufferedGameItem(item1);
        Assert.Throws<InvalidOperationException>(() => unbound.GetValue("Fuel"));
        Assert.Throws<InvalidOperationException>(() => unbound.SetValue("Fuel", 1));

        // MacroCommand receiving an unbound BufferedGameItem falls back cleanly to manager
        var unboundMacro = new MacroCommand(unbound, target => [new ActionCommand(() => target.SetValue("Fuel", 6))], manager);
        unboundMacro.Execute();
        Assert.Equal(6, item1.GetValue("Fuel"));

        // GetCurrentValue outside and inside active transaction, plus successful Execute(ICommand)
        Assert.Equal(6, manager.GetCurrentValue(item1, "Fuel"));
        manager.Execute(new ActionCommand(() =>
        {
            manager.Current!.Enlist(item1).SetValue("Fuel", 7);
            Assert.Equal(7, manager.GetCurrentValue(item1, "Fuel"));
        }));
        Assert.Equal(7, item1.GetValue("Fuel"));
        manager.Execute(tx =>
        {
            tx.Enlist(item1).SetValue("Fuel", 9);
            Assert.Equal(9, manager.GetCurrentValue(item1, "Fuel"));
        });
        Assert.Equal(9, item1.GetValue("Fuel"));

        // Closed transaction rejects further operations
        var closed = manager.BeginTransaction();
        var closedView = closed.Enlist(item1);
        Assert.Throws<ArgumentNullException>(() => closed.OnCommit(null!));
        closed.Commit();
        Assert.Throws<InvalidOperationException>(() => closed.Commit());
        Assert.Throws<InvalidOperationException>(() => closed.Rollback());
        Assert.Throws<InvalidOperationException>(() => closed.Enlist(item1));
        Assert.Throws<InvalidOperationException>(() => closed.BeginNested());
        Assert.Throws<InvalidOperationException>(() => closed.OnCommit(() => { }));
        Assert.Throws<InvalidOperationException>(() => closedView.GetValue("Fuel"));
        Assert.Throws<InvalidOperationException>(() => closedView.SetValue("Fuel", 1));

        // Committing parent with active nested child fails; Execute rolls back parent
        Assert.Throws<InvalidOperationException>(() => manager.Execute(parent =>
        {
            parent.Enlist(item1).SetValue("Fuel", 50);
            _ = parent.BeginNested();
        }));
        Assert.Equal(9, item1.GetValue("Fuel"));

        // Committing nested child after parent rolled back fails
        var parentTx = manager.BeginTransaction();
        var orphanedChild = parentTx.BeginNested();
        parentTx.Rollback();
        Assert.Throws<InvalidOperationException>(orphanedChild.Commit);
        orphanedChild.Rollback();

        // Multi-object MacroCommand with two items enlisted in the SAME active transaction succeeds
        using (var sharedTx = manager.BeginTransaction())
        {
            var e1 = sharedTx.Enlist(item1);
            var e2 = sharedTx.Enlist(item2);
            var sameTxMacro = new MacroCommand([e1, e2], targets =>
            [
                new ActionCommand(() =>
                {
                    targets[0].SetValue("Fuel", 12);
                    targets[1].SetValue("Fuel", 14);
                })
            ], manager);
            sameTxMacro.Execute();
            Assert.Equal(12, e1.GetValue("Fuel"));
            Assert.Equal(14, e2.GetValue("Fuel"));
            Assert.Equal(9, item1.GetValue("Fuel"));
            Assert.Equal(3, item2.GetValue("Fuel"));
            sharedTx.Commit();
        }
        Assert.Equal(12, item1.GetValue("Fuel"));
        Assert.Equal(14, item2.GetValue("Fuel"));

        // Cross-transaction and cross-manager enlistment guards
        using (var txA = manager.BeginTransaction())
        using (var txB = manager.BeginTransaction())
        {
            var crossTxMacro = new MacroCommand([txA.Enlist(item1), txB.Enlist(item2)], _ => []);
            Assert.Throws<InvalidOperationException>(crossTxMacro.Execute);

            var crossManagerMacro = new MacroCommand([txA.Enlist(item1)], _ => [], otherManager);
            Assert.Throws<InvalidOperationException>(crossManagerMacro.Execute);
        }

        // Exception thrown in OnCommit callback propagates without double-rollback
        var callbackFailure = new InvalidOperationException("Callback failed.");
        Assert.Same(callbackFailure, Assert.Throws<InvalidOperationException>(() =>
            manager.Execute(tx =>
            {
                tx.Enlist(item1).SetValue("Fuel", 20);
                tx.OnCommit(() => throw callbackFailure);
            })));
        Assert.Equal(20, item1.GetValue("Fuel"));
        Assert.Null(manager.Current);
    }

    [Fact]
    public void LogsObjectIdsForRocketsAndMeteoritesDuringStepExecution()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RocketAmmoCost = 1,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new MeteoriteSpawn(new(0, 5), 0d)],
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 5, Rockets: 1),
                new ShipSpawn(20, 2, new(5, 5), Math.PI, Fuel: 5)
            ]
        });

        battle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        battle.AdvanceStep();
        battle.AdvanceStep();

        var objectIds = battle.Transactions.ChangeLog.Entries.Select(entry => entry.ObjectId).Distinct().ToArray();
        Assert.Contains("Ship:10", objectIds);
        Assert.Contains(objectIds, id => id.StartsWith("Rocket:", StringComparison.Ordinal));
        Assert.Contains(objectIds, id => id.StartsWith("Meteorite:", StringComparison.Ordinal));
    }

    [Fact]
    public void RollsBackAllAlreadyWrittenPropertiesWhenCommitFailsMidway()
    {
        var manager = new GameTransactionManager();
        var item1 = new GameItem("Ship:1");
        item1.SetValue("Fuel", 10);
        var customOk = new CustomGameItem(new Dictionary<string, object>(StringComparer.Ordinal) { ["Shield"] = 2 });
        var writeFailure = new IOException("Simulated write failure.");
        var failingItem = new FailingGameItem(
            new Dictionary<string, object>(StringComparer.Ordinal) { ["Fuel"] = 5 },
            failOnKey: "Fuel",
            failure: writeFailure);

        var commitRan = false;
        var notifyRan = false;
        var tx = manager.BeginTransaction();
        var view1 = tx.Enlist(item1);
        var viewCustom = tx.Enlist(customOk);
        var viewFailing = tx.Enlist(failingItem);
        view1.SetValue("Fuel", 3);
        view1.SetValue("NewTag", "temporary");
        viewCustom.SetValue("Shield", 9);
        viewCustom.SetValue("AddedOnCustom", "x");
        viewFailing.SetValue("Fuel", 12);
        tx.OnCommit(() => commitRan = true);
        tx.OnNotification(() => notifyRan = true);

        Assert.Same(writeFailure, Assert.Throws<IOException>(tx.Commit));
        Assert.Equal(GameTransactionState.RolledBack, tx.State);
        Assert.False(manager.HasActiveTransactions);
        Assert.Equal(10, item1.GetValue("Fuel"));
        Assert.Throws<KeyNotFoundException>(() => item1.GetValue("NewTag"));
        Assert.Equal(2, customOk.GetValue("Shield"));
        Assert.Equal(5, failingItem.GetValue("Fuel"));
        Assert.False(commitRan);
        Assert.False(notifyRan);
        Assert.Empty(manager.ChangeLog.Entries);
        Assert.Equal(0, manager.CommitSequence);
    }

    [Fact]
    public void PreventsLostUpdatesOnConflictingIndependentTransactionsWhileAllowingDisjointCommits()
    {
        var manager = new GameTransactionManager();
        var item1 = new GameItem("Ship:1");
        item1.SetValue("Fuel", 10);
        item1.SetValue("Position", new Vector2D(0, 0));
        var item2 = new GameItem("Ship:2");
        item2.SetValue("Fuel", 5);

        // 1. Classic read-write lost update conflict
        using (var tx1 = manager.BeginTransaction())
        using (var tx2 = manager.BeginTransaction())
        {
            var v1 = tx1.Enlist(item1);
            var v2 = tx2.Enlist(item1);
            Assert.Equal(10, v1.GetValue("Fuel"));
            Assert.Equal(10, v2.GetValue("Fuel"));
            v1.SetValue("Fuel", 15);
            v2.SetValue("Fuel", 20);

            tx1.Commit();
            Assert.Equal(15, item1.GetValue("Fuel"));

            Assert.Throws<GameTransactionConflictException>(tx2.Commit);
            Assert.Equal(GameTransactionState.RolledBack, tx2.State);
            Assert.Equal(15, item1.GetValue("Fuel"));
            Assert.Single(manager.ChangeLog.Entries);
        }

        // 2. Blind write-write conflict (no read before write)
        using (var tx1 = manager.BeginTransaction())
        using (var tx2 = manager.BeginTransaction())
        {
            tx1.Enlist(item1).SetValue("Fuel", 30);
            tx2.Enlist(item1).SetValue("Fuel", 40);
            tx1.Commit();
            Assert.Throws<GameTransactionConflictException>(tx2.Commit);
            Assert.Equal(30, item1.GetValue("Fuel"));
        }

        // 3. Read-set conflict across nested transaction and different written property
        using (var tx1 = manager.BeginTransaction())
        using (var tx2 = manager.BeginTransaction())
        {
            using (var nested = tx2.BeginNested())
            {
                Assert.Equal(30, nested.Enlist(item1).GetValue("Fuel"));
                nested.Enlist(item1).SetValue("Position", new Vector2D(2, 2));
                nested.Commit();
            }
            tx1.Enlist(item1).SetValue("Fuel", 35);
            tx1.Commit();

            Assert.Throws<GameTransactionConflictException>(tx2.Commit);
            Assert.Equal(new Vector2D(0, 0), item1.GetValue("Position"));
        }

        // 4. Disjoint writes on different properties / objects succeed without false conflicts
        using (var tx1 = manager.BeginTransaction())
        using (var tx2 = manager.BeginTransaction())
        {
            tx1.Enlist(item1).SetValue("Position", new Vector2D(4, 5));
            tx2.Enlist(item2).SetValue("Fuel", 8);
            tx1.Commit();
            tx2.Commit();
        }
        Assert.Equal(new Vector2D(4, 5), item1.GetValue("Position"));
        Assert.Equal(8, item2.GetValue("Fuel"));
    }

    [Fact]
    public void IsolatesSubscriberExceptionsAfterCommitWithoutLosingObjectsEventsOrReExecuting()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            MovementFuelCost = 1,
            RocketAmmoCost = 1,
            InitialShips =
            [
                new(10, 1, new(1, 1), 0d, Fuel: 5, Rockets: 3),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });

        var err1 = new InvalidOperationException("Subscriber 1 failed on Move.");
        var err2 = new InvalidOperationException("Subscriber 2 failed on Fire.");
        var healthyEvents = new List<BattleEventKind>();

        battle.Submit(BattleOrder.Move(1, 10));
        battle.Submit(BattleOrder.Fire(1, 10));

        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.ShipPositionChanged)
                throw err1;
        };
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.RocketFired)
                throw err2;
        };
        battle.EventRecorded += e => healthyEvents.Add(e.Kind);

        // Both subscribers throw on different events inside ONE composite transaction -> AggregateException AFTER all complete!
        var aggregate = Assert.Throws<AggregateException>(() => battle.Transactions.Execute(_ =>
        {
            Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
            Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        }));
        Assert.Equal([err1, err2], aggregate.InnerExceptions);

        // Mandatory state (position, ammo, rocket creation, battle.Events) AND healthy subscriber delivery all succeeded!
        var snapshot = battle.GetSnapshot();
        Assert.Equal(new Vector2D(2, 1), snapshot.Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(4, snapshot.Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(2, snapshot.Ships.Single(s => s.ShipId == 10).Rockets);
        Assert.Single(snapshot.Rockets);
        Assert.Equal([BattleEventKind.ShipPositionChanged, BattleEventKind.RocketFired], healthyEvents);
        Assert.Contains(battle.Events, e => e.Kind == BattleEventKind.ShipPositionChanged);
        Assert.Contains(battle.Events, e => e.Kind == BattleEventKind.RocketFired);

        // Commands are ALREADY dequeued and committed -> calling ProcessNextCommand returns null (NO re-execution!).
        Assert.Null(battle.ProcessNextCommand());

        // Standalone order with throwing subscriber also creates rocket and does not re-execute.
        battle.Submit(BattleOrder.Fire(1, 10));
        healthyEvents.Clear();
        Assert.Same(err2, Assert.Throws<InvalidOperationException>(() => battle.ProcessNextCommand()));
        Assert.Equal(2, battle.GetSnapshot().Rockets.Count);
        Assert.Equal([BattleEventKind.RocketFired], healthyEvents);
        Assert.Null(battle.ProcessNextCommand());

        // Independent order failure does not roll back previously committed independent orders.
        var orderBattle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            MovementFuelCost = 2,
            InitialShips =
            [
                new(10, 1, new(1, 1), 0d, Fuel: 2),
                new(20, 2, new(5, 5), Math.PI, Fuel: 5)
            ]
        });
        orderBattle.Submit(BattleOrder.Move(1, 10));           // succeeds (fuel 2 -> 0, pos (2,1))
        orderBattle.Submit(BattleOrder.Move(1, 10));           // fails (InsufficientFuel)
        orderBattle.Submit(BattleOrder.RotateClockwise(1, 10)); // succeeds independently
        Assert.True(orderBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(OrderResult.InsufficientFuel, orderBattle.ProcessNextCommand()!.Value.Result);
        Assert.True(orderBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(2, 1), orderBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(0, orderBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);

        // OnNotification null guard
        using var checkTx = battle.Transactions.BeginTransaction();
        Assert.Throws<ArgumentNullException>(() => checkTx.OnNotification(null!));
    }

    [Fact]
    public void OrdersFireAlwaysExecutesInSingleTransactionRollingBackAmmoWhenPendingRocketReadFails()
    {
        var failure = new InvalidOperationException("Armed adapter failed while reading PendingRocket.");
        GameTransaction? observedDuringFire = null;
        var shouldFail = true;

        var battle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            RocketAmmoCost = 1,
            InitialShips =
            [
                new(10, 1, new(2, 2), 0d, Fuel: 5, Rockets: 3),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5, Rockets: 3)
            ]
        }, scope =>
        {
            var innerFactory = scope.Resolve<IArmedObjectAdapterFactory>("IArmedObject.AdapterFactory");
            scope.Register("IArmedObject.AdapterFactory", (active, _) => new InterceptingArmedFactory(
                innerFactory,
                () =>
                {
                    observedDuringFire = active.Transactions.Current;
                    if (shouldFail)
                        throw failure;
                }));
        });

        // Failure while reading PendingRocket after ConsumeRocket must roll back ammo, rocket spawn, and RocketFired event.
        battle.Submit(BattleOrder.Fire(1, 10));
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => battle.ProcessNextCommand()));
        Assert.NotNull(observedDuringFire);
        Assert.False(battle.Transactions.HasActiveTransactions);
        Assert.Equal(3, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Rockets);
        Assert.Empty(battle.GetSnapshot().Rockets);
        Assert.DoesNotContain(battle.Events, e => e.Kind == BattleEventKind.RocketFired);
        Assert.Empty(battle.Transactions.ChangeLog.Entries);

        // When PendingRocket succeeds, ammo deduction, rocket creation, and RocketFired commit atomically in one transaction.
        shouldFail = false;
        observedDuringFire = null;
        battle.Submit(BattleOrder.Fire(1, 10));
        Assert.Equal(OrderResult.Executed, battle.ProcessNextCommand()!.Value.Result);
        Assert.NotNull(observedDuringFire);
        Assert.False(battle.Transactions.HasActiveTransactions);
        Assert.Equal(2, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Rockets);
        Assert.Single(battle.GetSnapshot().Rockets);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.RocketFired);
    }

    private sealed class InterceptingArmedFactory(IArmedObjectAdapterFactory inner, Action onReadPending) : IArmedObjectAdapterFactory
    {
        public IArmedObject Create(IGameItem item) => new InterceptingArmed(inner.Create(item), onReadPending);
    }

    private sealed class InterceptingArmed(IArmedObject inner, Action onReadPending) : IArmedObject
    {
        public int PlayerId => inner.PlayerId;
        public Vector2D Position => inner.Position;
        public double Direction => inner.Direction;
        public PendingRocket PendingRocket
        {
            get
            {
                onReadPending();
                return inner.PendingRocket;
            }
            set => inner.PendingRocket = value;
        }
    }

    [Fact]
    public void EnforcesSafeSnapshotBoundaryBoundedChangeLogPruningAndTransactionStateValidation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameTransactionManager(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { MaxTransactionLogEntries = 0 }));

        var battle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            MaxTransactionLogEntries = 4,
            InitialShips =
            [
                new(10, 1, new(0, 0), 0d, Fuel: 10),
                new(20, 2, new(9, 9), Math.PI, Fuel: 10)
            ]
        });

        // Snapshot cannot be captured while a transaction is active.
        using (var open = battle.Transactions.BeginTransaction())
        {
            Assert.True(battle.Transactions.HasActiveTransactions);
            Assert.Throws<InvalidOperationException>(() => GameState.Create(1, 1, 2, battle, 2));
            open.Rollback();
        }
        Assert.False(battle.Transactions.HasActiveTransactions);

        // Execute 6 moves -> journal automatically bounded to latest 4 entries while LastTransactionId reaches 7 (id 1 was rolled back).
        for (var i = 0; i < 6; i++)
        {
            battle.Submit(BattleOrder.Move(1, 10));
            Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        }
        Assert.Equal(7, battle.Transactions.LastTransactionId);
        Assert.Equal(4, battle.Transactions.ChangeLog.Entries.Count);
        Assert.Equal([4L, 5L, 6L, 7L], battle.Transactions.ChangeLog.Entries.Select(e => e.TransactionId));

        // Explicit pruning removes unneeded entries while preserving LastTransactionId.
        Assert.Equal(2, battle.Transactions.PruneChangeLog(5));
        Assert.Equal([6L, 7L], battle.Transactions.ChangeLog.Entries.Select(e => e.TransactionId));
        Assert.Equal(7, battle.Transactions.LastTransactionId);

        // Round-trip preserves counter and remaining log; next transaction gets ID 8 (never reuses 1..7).
        var saved = System.Text.Json.JsonSerializer.Deserialize<GameState>(
            System.Text.Json.JsonSerializer.Serialize(GameState.Create(1, 1, 2, battle, 2), GameState.Json), GameState.Json)!;
        var restored = saved.Restore(null);
        Assert.Equal(7, restored.Transactions.LastTransactionId);
        Assert.Equal([6L, 7L], restored.Transactions.ChangeLog.Entries.Select(e => e.TransactionId));
        restored.Submit(BattleOrder.Move(1, 10));
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(8, restored.Transactions.LastTransactionId);
        Assert.Equal(8, restored.Transactions.ChangeLog.Entries[^1].TransactionId);

        // BattleFrame.Apply bounds merged transaction log to Config.MaxTransactionLogEntries and validates delta.
        var deltaEntries = Enumerable.Range(7, 5)
            .Select(id => new TransactionChangeState(id, "Ship:10", "Position", SerializedValue.FromObject(new Vector2D(1, 0))))
            .ToArray();
        var frame = new BattleFrame(0, BattleStatus.InProgress, null, 1, 0,
            saved.Battle.Ships, saved.Battle.Rockets, saved.Battle.Meteorites, [], [],
            saved.Battle.CommandQueue, new TransactionState(11, 11, deltaEntries));
        var applied = frame.Apply(saved.Battle, saved.Battle.Events);
        Assert.Equal(4, applied.Transactions!.ChangeLog.Length);
        Assert.Equal([8L, 9L, 10L, 11L], applied.Transactions.ChangeLog.Select(e => e.TransactionId));

        var badFrame = frame with { Transactions = new TransactionState(11, 11, null!) };
        Assert.Throws<InvalidDataException>(() => badFrame.Apply(saved.Battle, saved.Battle.Events));

        // Legacy BattleFrame without CommandQueue or Transactions preserves previous CommandQueue and Transactions.
        var legacyFrame = new BattleFrame(0, BattleStatus.InProgress, null, 1, 0,
            saved.Battle.Ships, saved.Battle.Rockets, saved.Battle.Meteorites, [], []);
        var legacyApplied = legacyFrame.Apply(saved.Battle, saved.Battle.Events);
        Assert.Equal(saved.Battle.CommandQueue, legacyApplied.CommandQueue);
        Assert.Equal(saved.Battle.Transactions, legacyApplied.Transactions);

        // Corrupted TransactionState rejected on Restore.
        var validEntry = new TransactionChangeState(1, "Ship:10", "Fuel", SerializedValue.FromObject(5));
        foreach (var badTx in new[]
        {
            new TransactionState(-1, 0, []),
            new TransactionState(1, -1, []),
            new TransactionState(1, 1, null!),
            new TransactionState(5, 5, [validEntry, validEntry, validEntry, validEntry, validEntry]),
            new TransactionState(1, 1, [null!]),
            new TransactionState(1, 1, [validEntry with { TransactionId = 0 }]),
            new TransactionState(1, 1, [validEntry with { TransactionId = 2 }]),
            new TransactionState(1, 1, [validEntry with { ObjectId = " " }]),
            new TransactionState(1, 1, [validEntry with { PropertyKey = " " }]),
            new TransactionState(1, 1, [validEntry with { NewValue = null! }])
        })
        {
            var broken = saved with { Battle = saved.Battle with { Transactions = badTx } };
            Assert.Throws<InvalidDataException>(() => broken.Validate());
        }

        // Invalid MaxTransactionLogEntries in restored BattleConfig rejected.
        var badConfig = saved with { Battle = saved.Battle with { Config = saved.Battle.Config with { MaxTransactionLogEntries = 0 } } };
        Assert.Throws<InvalidDataException>(() => badConfig.Validate());
    }

    private sealed class FailingGameItem(Dictionary<string, object> values, string failOnKey, Exception failure) : IGameItem
    {
        public object GetValue(string key) => values[key];

        public void SetValue(string key, object value)
        {
            if (key == failOnKey)
                throw failure;
            values[key] = value;
        }
    }

    private sealed class CustomGameItem(Dictionary<string, object> values) : IGameItem
    {
        public int WriteCount { get; private set; }

        public object GetValue(string key) => values[key];

        public void SetValue(string key, object value)
        {
            WriteCount++;
            values[key] = value;
        }
    }

    private sealed class QueueSnapshotSink : IBattleSnapshotSink
    {
        private readonly object gate = new();
        private readonly Dictionary<(int BattleId, int Step), TaskCompletionSource> waiters = new();
        private readonly HashSet<(int BattleId, int Step)> seen = [];

        public void Enqueue(BattleSnapshotRequest request)
        {
            lock (gate)
            {
                var key = (request.BattleId, request.Snapshot.Step);
                seen.Add(key);
                if (waiters.Remove(key, out var waiter))
                    waiter.TrySetResult();
            }
        }

        public Task WaitForStepAsync(int battleId, int step)
        {
            lock (gate)
            {
                var key = (battleId, step);
                if (seen.Contains(key))
                    return Task.CompletedTask;
                if (!waiters.TryGetValue(key, out var waiter))
                {
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    waiters[key] = waiter;
                }
                return waiter.Task;
            }
        }
    }
}
