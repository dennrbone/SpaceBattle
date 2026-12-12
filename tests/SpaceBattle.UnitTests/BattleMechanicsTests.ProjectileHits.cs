using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class BattleMechanicsTests
{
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
}
