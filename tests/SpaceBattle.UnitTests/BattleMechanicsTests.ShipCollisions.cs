using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class BattleMechanicsTests
{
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
    public void BouncesShipsWhenOneIsStationary()
    {
        var battle = new Battle(new BattleConfig { ShipCollisionBehavior = ShipCollisionBehavior.Bounce });
        var stationary = battle.AddShip(10, 1, new(2, 2), new(0, 0), 0);
        var moving = battle.AddShip(20, 2, new(2, 2), new(-1, 0), 0);

        Assert.Equal(BattleStatus.InProgress, battle.AdvanceStep().Status);

        Assert.Equal(new Vector2D(2, 2), stationary.Position);
        Assert.Equal(new Vector2D(3, 2), moving.Position);
    }
}
