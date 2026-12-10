using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class BattleMechanicsTests
{
    [Fact]
    public void InitializesTwoFleetsFromConfigAndExposesBattleSnapshot()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 8,
            Height = 6,
            ShipSpeed = 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 5, Rockets: 3),
                new ShipSpawn(11, 1, new(0, 1), 0d, Fuel: 10, Rockets: 0, IsTanker: true),
                new ShipSpawn(20, 2, new(6, 4), Math.PI, Fuel: 4, Rockets: 2),
                new ShipSpawn(21, 2, new(7, 4), Math.PI, Fuel: 9, Rockets: 0, IsTanker: true, Speed: 1)
            ]
        });

        var snapshot = battle.GetSnapshot();
        Assert.Equal(8, snapshot.Width);
        Assert.Equal(6, snapshot.Height);
        Assert.Equal(0, snapshot.Step);
        Assert.Equal(0, battle.Step);
        Assert.Equal(BattleStatus.InProgress, snapshot.Status);
        Assert.Equal(BattleStatus.InProgress, battle.Status);
        Assert.Null(snapshot.WinnerPlayerId);
        Assert.Null(battle.WinnerPlayerId);
        Assert.Equal(4, snapshot.Ships.Count);
        Assert.Empty(snapshot.Rockets);
        Assert.Empty(snapshot.Meteorites);

        var p1Fighter = Assert.Single(snapshot.Ships, ship => ship.ShipId == 10);
        Assert.Equal((1, new Vector2D(1, 1), 0d, new Vector2D(2, 0), 5, 3, false, true),
            (p1Fighter.PlayerId, p1Fighter.Position, p1Fighter.Direction, p1Fighter.Velocity, p1Fighter.Fuel, p1Fighter.Rockets, p1Fighter.IsTanker, p1Fighter.IsActive));

        var p2Tanker = Assert.Single(snapshot.Ships, ship => ship.ShipId == 21);
        Assert.Equal((2, new Vector2D(7, 4), Math.PI, new Vector2D(-1, 0), 9, 0, true, true),
            (p2Tanker.PlayerId, p2Tanker.Position, p2Tanker.Direction, p2Tanker.Velocity, p2Tanker.Fuel, p2Tanker.Rockets, p2Tanker.IsTanker, p2Tanker.IsActive));

        Assert.Equal(
            [BattleEventKind.BattleObjectsCreated, BattleEventKind.BattleStarted],
            battle.Events.Select(e => e.Kind).ToArray());
    }

    [Fact]
    public void RotatesClockwiseAndCounterClockwiseAndMovesWithFuelRule()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            ShipSpeed = 2,
            RotationStepRadians = Math.PI / 2,
            MovementFuelCost = 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(2, 2), 0d, Fuel: 3),
                new ShipSpawn(20, 2, new(5, 5), Math.PI, Fuel: 3)
            ]
        });

        battle.Submit(BattleOrder.RotateCounterClockwise(1, 10));
        battle.Submit(BattleOrder.Move(1, 10));
        battle.Submit(BattleOrder.RotateClockwise(1, 10));
        battle.Submit(BattleOrder.RotateClockwise(1, 10));
        battle.Submit(BattleOrder.Move(1, 10));

        var ccw = battle.ProcessNextCommand()!.Value;
        Assert.True(ccw.Succeeded);
        Assert.Equal(Math.PI / 2, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Direction, 6);

        var moveUp = battle.ProcessNextCommand()!.Value;
        Assert.True(moveUp.Succeeded);
        var shipAfterUp = battle.GetSnapshot().Ships.Single(s => s.ShipId == 10);
        Assert.Equal((new Vector2D(2, 4), 1), (shipAfterUp.Position, shipAfterUp.Fuel));

        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(-Math.PI / 2, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Direction, 6);

        var rejectedMove = battle.ProcessNextCommand()!.Value;
        Assert.False(rejectedMove.Succeeded);
        Assert.Equal(OrderResult.InsufficientFuel, rejectedMove.Result);
        Assert.Equal(new Vector2D(2, 4), battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
    }

    [Fact]
    public void FiresRocketsWithAmmoLimitAndRejectsWhenOutOfAmmo()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RocketSpeed = 2,
            RocketAmmoCost = 1,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 2), 0d, Fuel: 0, Rockets: 1),
                new ShipSpawn(20, 2, new(5, 5), Math.PI, Fuel: 0, Rockets: 0)
            ]
        });

        battle.Submit(BattleOrder.Fire(1, 10));
        battle.Submit(BattleOrder.Fire(1, 10));

        var first = battle.ProcessNextCommand()!.Value;
        Assert.True(first.Succeeded);
        var afterFirst = battle.GetSnapshot();
        Assert.Equal(0, afterFirst.Ships.Single(s => s.ShipId == 10).Rockets);
        var rocket = Assert.Single(afterFirst.Rockets);
        Assert.True(rocket.Id > 0);
        Assert.Equal((1, new Vector2D(1, 2), 0d, new Vector2D(2, 0)),
            (rocket.OwnerPlayerId, rocket.Position, rocket.Direction, rocket.Velocity));
        var firedEvent = Assert.Single(battle.Events, e => e.Kind == BattleEventKind.RocketFired);
        Assert.Equal((1, 10, rocket.Id, new Vector2D(1, 2)),
            (firedEvent.PlayerId, firedEvent.ShipId, firedEvent.ObjectId, firedEvent.Position));

        var second = battle.ProcessNextCommand()!.Value;
        Assert.False(second.Succeeded);
        Assert.Equal(OrderResult.InsufficientRockets, second.Result);
        var rejectedEvent = battle.Events.Last(e => e.Kind == BattleEventKind.OrderRejected);
        Assert.Equal((1, 10, OrderResult.InsufficientRockets),
            (rejectedEvent.PlayerId, rejectedEvent.ShipId, rejectedEvent.RejectionReason));
        Assert.Single(battle.GetSnapshot().Rockets);
        Assert.Equal(0, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Rockets);

        var step1 = battle.AdvanceStep();
        Assert.Equal(BattleStatus.InProgress, step1.Status);
        Assert.Equal(new Vector2D(3, 2), Assert.Single(battle.GetSnapshot().Rockets).Position);
    }

    [Fact]
    public void FiresRocketsWhenAmmoLimitIsDisabled()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RocketSpeed = 1,
            RocketAmmoCost = null,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 0, Rockets: 0),
                new ShipSpawn(20, 2, new(5, 5), Math.PI, Fuel: 0, Rockets: 0)
            ]
        });

        battle.Submit(BattleOrder.Fire(1, 10));
        var outcome = battle.ProcessNextCommand()!.Value;

        Assert.True(outcome.Succeeded);
        Assert.Single(battle.GetSnapshot().Rockets);
        Assert.Equal(0, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Rockets);
    }

    [Fact]
    public void TransfersFuelFromOwnAvailableTankerAndPreservesBalancesOnRejection()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RefuelEnabled = true,
            MaxFuelTransfer = 4,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 1),
                new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(12, 1, new(1, 3), 0d, Fuel: 5, IsTanker: false),
                new ShipSpawn(20, 2, new(4, 1), Math.PI, Fuel: 8, IsTanker: true)
            ]
        });

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 3));
        var first = battle.ProcessNextCommand()!.Value;
        Assert.True(first.Succeeded);
        Assert.Equal(4, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(2, battle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 5));
        var partial = battle.ProcessNextCommand()!.Value;
        Assert.True(partial.Succeeded);
        Assert.Equal(6, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(0, battle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);
        var transferEvent = battle.Events.Last(e => e.Kind == BattleEventKind.FuelTransferred);
        Assert.Equal((1, 10, 11, 2), (transferEvent.PlayerId, transferEvent.ShipId, transferEvent.SecondaryShipId, transferEvent.Amount));

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 1));
        var emptyTanker = battle.ProcessNextCommand()!.Value;
        Assert.False(emptyTanker.Succeeded);
        Assert.Equal(OrderResult.InsufficientFuel, emptyTanker.Result);
        Assert.Equal(6, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(0, battle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 0));
        var nonPositive = battle.ProcessNextCommand()!.Value;
        Assert.Equal(OrderResult.InvalidRefuelAmount, nonPositive.Result);

        battle.Submit(BattleOrder.Refuel(1, 10, 10, 1));
        Assert.Equal(OrderResult.TankerUnavailable, battle.ProcessNextCommand()!.Value.Result);

        battle.Submit(BattleOrder.Refuel(1, 10, 99, 1));
        Assert.Equal(OrderResult.TankerUnavailable, battle.ProcessNextCommand()!.Value.Result);

        battle.Submit(BattleOrder.Refuel(1, 10, 20, 1));
        Assert.Equal(OrderResult.TankerUnavailable, battle.ProcessNextCommand()!.Value.Result);

        battle.Submit(BattleOrder.Refuel(1, 10, 12, 1));
        Assert.Equal(OrderResult.TankerUnavailable, battle.ProcessNextCommand()!.Value.Result);
        Assert.Equal(5, battle.GetSnapshot().Ships.Single(s => s.ShipId == 12).Fuel);
        Assert.Equal(8, battle.GetSnapshot().Ships.Single(s => s.ShipId == 20).Fuel);
    }

    [Fact]
    public void RejectsRefuelWhenDisabledOrTankerIsDisabled()
    {
        var disabledRuleBattle = new Battle(new BattleConfig
        {
            Width = 5,
            Height = 5,
            RefuelEnabled = false,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 1),
                new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(20, 2, new(4, 4), Math.PI, Fuel: 3)
            ]
        });

        disabledRuleBattle.Submit(BattleOrder.Refuel(1, 10, 11, 2));
        var disabledOutcome = disabledRuleBattle.ProcessNextCommand()!.Value;
        Assert.False(disabledOutcome.Succeeded);
        Assert.Equal(OrderResult.RefuelDisabled, disabledOutcome.Result);
        Assert.Equal(1, disabledRuleBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(5, disabledRuleBattle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        var destroyedTankerBattle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RefuelEnabled = true,
            MaxFuelTransfer = 3,
            RocketSpeed = 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(0, 0), 0d, Fuel: 1),
                new ShipSpawn(11, 1, new(2, 2), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(20, 2, new(4, 2), Math.PI, Fuel: 3, Rockets: 1)
            ]
        });

        destroyedTankerBattle.Submit(BattleOrder.Fire(2, 20));
        Assert.True(destroyedTankerBattle.ProcessNextCommand()!.Value.Succeeded);
        destroyedTankerBattle.AdvanceStep();
        Assert.False(destroyedTankerBattle.GetSnapshot().Ships.Single(s => s.ShipId == 11).IsActive);

        destroyedTankerBattle.Submit(BattleOrder.Refuel(1, 10, 11, 2));
        Assert.Equal(OrderResult.TankerUnavailable, destroyedTankerBattle.ProcessNextCommand()!.Value.Result);
        Assert.Equal(1, destroyedTankerBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(5, destroyedTankerBattle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        destroyedTankerBattle.Submit(BattleOrder.Move(1, 11));
        Assert.Equal(OrderResult.ShipDisabled, destroyedTankerBattle.ProcessNextCommand()!.Value.Result);
    }

    [Fact]
    public void SpawnsMeteoritesPeriodicallyMovesThemSlowerThanShipsAndDeterminesWinner()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            ShipSpeed = 2,
            MeteoriteSpeed = 1,
            MeteoriteSpawnPeriod = 2,
            MeteoriteSpawns =
            [
                new MeteoriteSpawn(new(0, 2), 0d),
                new MeteoriteSpawn(new(5, 0), 0d)
            ],
            InitialShips =
            [
                new ShipSpawn(10, 1, new(0, 4), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(2, 2), Math.PI, Fuel: 0)
            ]
        });

        battle.Submit(BattleOrder.Move(1, 10));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(2, 4), battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);

        var step1 = battle.AdvanceStep();
        Assert.Equal((1, BattleStatus.InProgress, (int?)null), (step1.Step, step1.Status, step1.WinnerPlayerId));
        Assert.Empty(battle.GetSnapshot().Meteorites);

        var step2 = battle.AdvanceStep();
        Assert.Equal(BattleStatus.InProgress, step2.Status);
        var spawned = Assert.Single(battle.GetSnapshot().Meteorites);
        Assert.True(spawned.Id > 0);
        Assert.Equal((new Vector2D(0, 2), 0d, new Vector2D(1, 0)), (spawned.Position, spawned.Direction, spawned.Velocity));

        var step3 = battle.AdvanceStep();
        Assert.Equal(BattleStatus.InProgress, step3.Status);
        Assert.Equal(new Vector2D(1, 2), Assert.Single(battle.GetSnapshot().Meteorites).Position);

        var step4 = battle.AdvanceStep();
        Assert.Equal((4, BattleStatus.Won, (int?)1), (step4.Step, step4.Status, step4.WinnerPlayerId));
        Assert.False(battle.GetSnapshot().Ships.Single(s => s.ShipId == 20).IsActive);
        Assert.Equal(2, battle.GetSnapshot().Meteorites.Count);

        var afterEndStep = battle.AdvanceStep();
        Assert.Equal((4, BattleStatus.Won, (int?)1), (afterEndStep.Step, afterEndStep.Status, afterEndStep.WinnerPlayerId));

        battle.Submit(BattleOrder.Move(1, 10));
        Assert.Equal(OrderResult.BattleFinished, battle.ProcessNextCommand()!.Value.Result);
    }

    [Fact]
    public void RemovesOffFieldMeteoritesAndRocketsAndSkipsMeteoriteSpawnWhenDisabled()
    {
        var singleFleetBattle = new Battle(new BattleConfig
        {
            Width = 3,
            Height = 3,
            RocketSpeed = 2,
            MeteoriteSpeed = 1,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new MeteoriteSpawn(new(2, 0), 0d)],
            InitialShips = [new ShipSpawn(10, 1, new(2, 2), 0d, Fuel: 0, Rockets: 1)]
        });

        singleFleetBattle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(singleFleetBattle.ProcessNextCommand()!.Value.Succeeded);

        singleFleetBattle.AdvanceStep();
        Assert.Empty(singleFleetBattle.GetSnapshot().Rockets);
        Assert.Single(singleFleetBattle.GetSnapshot().Meteorites);
        Assert.Equal(BattleStatus.InProgress, singleFleetBattle.Status);

        singleFleetBattle.AdvanceStep();
        Assert.Single(singleFleetBattle.GetSnapshot().Meteorites);

        var noMeteoriteBattle = new Battle(new BattleConfig
        {
            Width = 4,
            Height = 4,
            MeteoriteSpawnPeriod = null,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(0, 0), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(3, 3), Math.PI, Fuel: 0)
            ]
        });

        noMeteoriteBattle.AdvanceStep();
        noMeteoriteBattle.AdvanceStep();
        Assert.Empty(noMeteoriteBattle.GetSnapshot().Meteorites);
        Assert.Equal(BattleStatus.InProgress, noMeteoriteBattle.Status);
    }

    [Fact]
    public void AdvancesBattleWhenRocketAndMeteoriteVelocitiesRoundToZero()
    {
        var battle = new Battle(new BattleConfig
        {
            RocketSpeed = 0.25,
            MeteoriteSpeed = 0.25,
            MeteoriteSpawnPeriod = 2,
            MeteoriteSpawns = [new MeteoriteSpawn(new(3, 3), 0d)],
            InitialShips = [new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 0, Rockets: 1)]
        });
        battle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);

        battle.AdvanceStep();
        battle.AdvanceStep();
        Assert.Equal(3, battle.AdvanceStep().Step);

        var snapshot = battle.GetSnapshot();
        Assert.Equal(new Vector2D(1, 1), Assert.Single(snapshot.Rockets).Position);
        Assert.Equal(new Vector2D(3, 3), Assert.Single(snapshot.Meteorites).Position);
    }

    [Fact]
    public void BouncesShipsWhenOneIsStationary()
    {
        var battle = new Battle(new BattleConfig { ShipCollisionBehavior = ShipCollisionBehavior.Bounce });
        var stationary = battle.AddShip(10, 1, new(2, 2), new(0, 0), 0);
        var moving = battle.AddShip(20, 2, new(2, 2), new(-1, 0), 0);

        Assert.Equal(BattleStatus.InProgress, battle.AdvanceStep().Status);

        Assert.Equal(new Vector2D(2, 2), stationary.Position);
        Assert.Equal(new Vector2D(3, 2), moving.Position);
    }

    [Fact]
    public void SwitchesShipCollisionBetweenDestroyAndBounceUsingOnlyConfiguration()
    {
        static BattleConfig CreateConfig(ShipCollisionBehavior behavior) => new()
        {
            Width = 5,
            Height = 5,
            ShipSpeed = 1,
            ShipCollisionBehavior = behavior,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 2), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(3, 2), Math.PI, Fuel: 0)
            ]
        };

        var destroyBattle = new Battle(CreateConfig(ShipCollisionBehavior.Destroy));
        destroyBattle.Submit(BattleOrder.Move(1, 10));
        destroyBattle.Submit(BattleOrder.Move(2, 20));
        Assert.True(destroyBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.True(destroyBattle.ProcessNextCommand()!.Value.Succeeded);

        var destroyStep = destroyBattle.AdvanceStep();
        Assert.Equal((1, BattleStatus.Draw, (int?)null), (destroyStep.Step, destroyStep.Status, destroyStep.WinnerPlayerId));
        Assert.All(destroyBattle.GetSnapshot().Ships, ship => Assert.False(ship.IsActive));
        Assert.Contains(destroyBattle.Events, e => e.Kind == BattleEventKind.BattleDrawn);

        var bounceBattle = new Battle(CreateConfig(ShipCollisionBehavior.Bounce));
        bounceBattle.Submit(BattleOrder.Move(1, 10));
        bounceBattle.Submit(BattleOrder.Move(2, 20));
        Assert.True(bounceBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.True(bounceBattle.ProcessNextCommand()!.Value.Succeeded);

        var bounceStep = bounceBattle.AdvanceStep();
        Assert.Equal((1, BattleStatus.InProgress, (int?)null), (bounceStep.Step, bounceStep.Status, bounceStep.WinnerPlayerId));
        var bouncedFirst = bounceBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10);
        var bouncedSecond = bounceBattle.GetSnapshot().Ships.Single(s => s.ShipId == 20);
        Assert.True(bouncedFirst.IsActive);
        Assert.True(bouncedSecond.IsActive);
        Assert.Equal((new Vector2D(1, 2), new Vector2D(-1, 0)), (bouncedFirst.Position, bouncedFirst.Velocity));
        Assert.Equal((new Vector2D(3, 2), new Vector2D(1, 0)), (bouncedSecond.Position, bouncedSecond.Velocity));

        var edgeBounceBattle = new Battle(new BattleConfig
        {
            Width = 4,
            Height = 4,
            ShipSpeed = 1,
            ShipCollisionBehavior = ShipCollisionBehavior.Bounce,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(0, 2), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(1, 2), Math.PI, Fuel: 0)
            ]
        });

        edgeBounceBattle.Submit(BattleOrder.Move(2, 20));
        Assert.True(edgeBounceBattle.ProcessNextCommand()!.Value.Succeeded);
        edgeBounceBattle.AdvanceStep();

        var edgeShip = edgeBounceBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10);
        var pushedShip = edgeBounceBattle.GetSnapshot().Ships.Single(s => s.ShipId == 20);
        Assert.True(edgeShip.IsActive);
        Assert.True(pushedShip.IsActive);
        Assert.Equal((new Vector2D(0, 2), new Vector2D(-1, 0)), (edgeShip.Position, edgeShip.Velocity));
        Assert.Equal((new Vector2D(1, 2), new Vector2D(1, 0)), (pushedShip.Position, pushedShip.Velocity));
    }

    [Fact]
    public void SimultaneousRocketHitsEndTheBattleInADraw()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RocketSpeed = 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 2), 0d, Fuel: 0, Rockets: 1),
                new ShipSpawn(20, 2, new(3, 2), Math.PI, Fuel: 0, Rockets: 1)
            ]
        });

        battle.Submit(BattleOrder.Fire(1, 10));
        battle.Submit(BattleOrder.Fire(2, 20));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);

        var stepResult = battle.AdvanceStep();
        Assert.Equal((1, BattleStatus.Draw, (int?)null), (stepResult.Step, stepResult.Status, stepResult.WinnerPlayerId));
        Assert.Empty(battle.GetSnapshot().Rockets);
        Assert.All(battle.GetSnapshot().Ships, ship => Assert.False(ship.IsActive));
    }

    [Fact]
    public void EmitsStateChangeEventsOnlyAfterUpdatingBattleState()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            ShipSpeed = 1,
            RocketSpeed = 2,
            MovementFuelCost = 1,
            RocketAmmoCost = 1,
            RefuelEnabled = true,
            MaxFuelTransfer = 3,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 2, Rockets: 2),
                new ShipSpawn(11, 1, new(0, 1), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(20, 2, new(5, 5), Math.PI, Fuel: 2)
            ]
        });

        var observed = new List<BattleEventKind>();
        battle.EventRecorded += battleEvent =>
        {
            var snapshot = battle.GetSnapshot();
            if (battleEvent.Kind == BattleEventKind.ShipPositionChanged)
            {
                observed.Add(battleEvent.Kind);
                Assert.Equal(new Vector2D(2, 1), snapshot.Ships.Single(s => s.ShipId == 10).Position);
                Assert.Equal(1, snapshot.Ships.Single(s => s.ShipId == 10).Fuel);
            }
            else if (battleEvent.Kind == BattleEventKind.ShipDirectionChanged)
            {
                observed.Add(battleEvent.Kind);
                Assert.Equal(Math.PI / 2, snapshot.Ships.Single(s => s.ShipId == 10).Direction, 6);
            }
            else if (battleEvent.Kind == BattleEventKind.RocketFired)
            {
                observed.Add(battleEvent.Kind);
                Assert.Single(snapshot.Rockets);
                Assert.Equal(1, snapshot.Ships.Single(s => s.ShipId == 10).Rockets);
            }
            else if (battleEvent.Kind == BattleEventKind.FuelTransferred)
            {
                observed.Add(battleEvent.Kind);
                Assert.Equal(4, snapshot.Ships.Single(s => s.ShipId == 10).Fuel);
                Assert.Equal(2, snapshot.Ships.Single(s => s.ShipId == 11).Fuel);
            }
        };

        battle.Submit(BattleOrder.Move(1, 10));
        battle.Submit(BattleOrder.RotateCounterClockwise(1, 10));
        battle.Submit(BattleOrder.Fire(1, 10));
        battle.Submit(BattleOrder.Refuel(1, 10, 11, 3));

        while (battle.ProcessNextCommand() is { } outcome)
            Assert.True(outcome.Succeeded);

        Assert.Equal(
            [
                BattleEventKind.ShipPositionChanged,
                BattleEventKind.ShipDirectionChanged,
                BattleEventKind.RocketFired,
                BattleEventKind.FuelTransferred
            ],
            observed);
    }

    [Fact]
    public void RejectsInvalidBattleConfiguration()
    {
        Assert.Throws<ArgumentNullException>(() => new Battle(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { ShipSpeed = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { RocketSpeed = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { MeteoriteSpeed = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { RotationStepRadians = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { RocketAmmoCost = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { RefuelEnabled = true, MaxFuelTransfer = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { MeteoriteSpawnPeriod = 0 }));
        Assert.Throws<ArgumentException>(() => new Battle(new BattleConfig { MeteoriteSpawnPeriod = 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig
        {
            Width = 3,
            Height = 3,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new MeteoriteSpawn(new(3, 0), 0d)]
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig
        {
            Width = 3,
            Height = 3,
            InitialShips = [new ShipSpawn(1, 1, new(3, 0), 0d, Fuel: 0)]
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig
        {
            InitialShips = [new ShipSpawn(1, 1, new(0, 0), 0d, Fuel: 0, Speed: -1)]
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig
        {
            InitialShips = [new ShipSpawn(1, 1, new(0, 0), 0d, Fuel: 0, Rockets: -1)]
        }));
    }

    [Fact]
    public void DetectsIntermediateRocketAndMeteoriteHitsAndRespectsAllowFriendlyFire()
    {
        var noFriendlyFireBattle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RocketSpeed = 2,
            AllowFriendlyFire = false,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 2), 0d, Fuel: 0, Rockets: 1),
                new ShipSpawn(11, 1, new(2, 2), 0d, Fuel: 0, Rockets: 0),
                new ShipSpawn(20, 2, new(3, 2), Math.PI, Fuel: 0, Rockets: 0)
            ]
        });

        noFriendlyFireBattle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(noFriendlyFireBattle.ProcessNextCommand()!.Value.Succeeded);
        var stepNoFf = noFriendlyFireBattle.AdvanceStep();
        Assert.Equal((BattleStatus.Won, (int?)1), (stepNoFf.Status, stepNoFf.WinnerPlayerId));
        Assert.True(noFriendlyFireBattle.GetSnapshot().Ships.Single(s => s.ShipId == 11).IsActive);
        Assert.False(noFriendlyFireBattle.GetSnapshot().Ships.Single(s => s.ShipId == 20).IsActive);

        var friendlyFireBattle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RocketSpeed = 2,
            AllowFriendlyFire = true,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 2), 0d, Fuel: 0, Rockets: 1),
                new ShipSpawn(11, 1, new(2, 2), 0d, Fuel: 0, Rockets: 0),
                new ShipSpawn(20, 2, new(3, 2), Math.PI, Fuel: 0, Rockets: 0)
            ]
        });

        friendlyFireBattle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(friendlyFireBattle.ProcessNextCommand()!.Value.Succeeded);
        var stepFf = friendlyFireBattle.AdvanceStep();
        Assert.Equal(BattleStatus.InProgress, stepFf.Status);
        Assert.Empty(friendlyFireBattle.GetSnapshot().Rockets);
        Assert.False(friendlyFireBattle.GetSnapshot().Ships.Single(s => s.ShipId == 11).IsActive);
        Assert.True(friendlyFireBattle.GetSnapshot().Ships.Single(s => s.ShipId == 20).IsActive);

        var intermediateHitBattle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RocketSpeed = 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 2), 0d, Fuel: 0, Rockets: 1),
                new ShipSpawn(20, 2, new(2, 2), Math.PI, Fuel: 0, Rockets: 0),
                new ShipSpawn(21, 2, new(3, 2), Math.PI, Fuel: 0, Rockets: 0)
            ]
        });

        intermediateHitBattle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(intermediateHitBattle.ProcessNextCommand()!.Value.Succeeded);
        intermediateHitBattle.AdvanceStep();
        Assert.Empty(intermediateHitBattle.GetSnapshot().Rockets);
        Assert.False(intermediateHitBattle.GetSnapshot().Ships.Single(s => s.ShipId == 20).IsActive);
        Assert.True(intermediateHitBattle.GetSnapshot().Ships.Single(s => s.ShipId == 21).IsActive);

        var fastMeteoriteBattle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            MeteoriteSpeed = 2,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new MeteoriteSpawn(new(0, 2), 0d)],
            InitialShips =
            [
                new ShipSpawn(10, 1, new(0, 5), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(1, 2), Math.PI, Fuel: 0)
            ]
        });

        fastMeteoriteBattle.AdvanceStep();
        Assert.True(fastMeteoriteBattle.GetSnapshot().Ships.Single(s => s.ShipId == 20).IsActive);
        var hitStep = fastMeteoriteBattle.AdvanceStep();
        Assert.Equal((BattleStatus.Won, (int?)1), (hitStep.Status, hitStep.WinnerPlayerId));
        Assert.False(fastMeteoriteBattle.GetSnapshot().Ships.Single(s => s.ShipId == 20).IsActive);
    }

    [Fact]
    public void SeparatesShipsOnSameDirectionAndEdgeBounceCollisions()
    {
        var sameDirectionBattle = new Battle(new BattleConfig
        {
            Width = 5,
            Height = 5,
            ShipSpeed = 1,
            ShipCollisionBehavior = ShipCollisionBehavior.Bounce,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 2), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(2, 2), 0d, Fuel: 0)
            ]
        });

        sameDirectionBattle.Submit(BattleOrder.Move(1, 10));
        Assert.True(sameDirectionBattle.ProcessNextCommand()!.Value.Succeeded);
        sameDirectionBattle.AdvanceStep();

        var afterSameDir = sameDirectionBattle.GetSnapshot().Ships;
        Assert.All(afterSameDir, ship => Assert.True(ship.IsActive));
        Assert.NotEqual(afterSameDir[0].Position, afterSameDir[1].Position);

        var sameDirectionEdgeBattle = new Battle(new BattleConfig
        {
            Width = 4,
            Height = 4,
            ShipSpeed = 1,
            ShipCollisionBehavior = ShipCollisionBehavior.Bounce,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(0, 2), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(0, 1), Math.PI / 2, Fuel: 0),
                new ShipSpawn(30, 1, new(0, 3), 0d, Fuel: 0)
            ]
        });

        sameDirectionEdgeBattle.Submit(BattleOrder.Move(2, 20));
        sameDirectionEdgeBattle.Submit(BattleOrder.RotateClockwise(2, 20));
        Assert.True(sameDirectionEdgeBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.True(sameDirectionEdgeBattle.ProcessNextCommand()!.Value.Succeeded);
        sameDirectionEdgeBattle.AdvanceStep();

        var afterEdge = sameDirectionEdgeBattle.GetSnapshot().Ships;
        Assert.All(afterEdge, ship => Assert.True(ship.IsActive));
        Assert.Equal(3, afterEdge.Select(ship => ship.Position).Distinct().Count());
    }

    [Fact]
    public void KeepsExactDirectionAfterFourThousandRotationsWithoutFloatingPointDrift()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 5,
            Height = 5,
            RotationStepRadians = Math.PI / 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(2, 2), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(4, 4), Math.PI, Fuel: 0)
            ]
        });

        for (var i = 0; i < 4000; i++)
        {
            battle.Submit(BattleOrder.RotateClockwise(1, 10));
            battle.ProcessNextCommand();
        }

        Assert.Equal(0d, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Direction);

        for (var i = 0; i < 4000; i++)
        {
            battle.Submit(BattleOrder.RotateCounterClockwise(1, 10));
            battle.ProcessNextCommand();
        }

        Assert.Equal(0d, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Direction);
    }
}
