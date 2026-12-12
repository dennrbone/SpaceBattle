using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class BattleMechanicsTests
{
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
