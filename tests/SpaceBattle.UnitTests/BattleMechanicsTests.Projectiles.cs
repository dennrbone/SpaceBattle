using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class BattleMechanicsTests
{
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
}
