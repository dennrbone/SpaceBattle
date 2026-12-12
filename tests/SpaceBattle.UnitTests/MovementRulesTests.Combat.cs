using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class MovementRulesTests
{
    [Fact]
    public void SupportsJsonFuelRulesForRotationAtomicReverseFireAndCustomCollisionStrategy()
    {
        var rotationFuelBattle = new Battle(new BattleConfig
        {
            Width = 5,
            Height = 5,
            MovementFuelCost = 2,
            RuleConfigs = new Dictionary<string, string>
            {
                ["RotateClockwise"] = """["Commands.CheckFuel", "Commands.BurnFuel", "Commands.RotateClockwise"]"""
            },
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 2),
                new ShipSpawn(20, 2, new(4, 4), Math.PI, Fuel: 2)
            ]
        });

        rotationFuelBattle.Submit(BattleOrder.RotateClockwise(1, 10));
        rotationFuelBattle.Submit(BattleOrder.RotateClockwise(1, 10));
        Assert.True(rotationFuelBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal((-Math.PI / 2, 0),
            (rotationFuelBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Direction,
                rotationFuelBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel));

        var failedRotate = rotationFuelBattle.ProcessNextCommand()!.Value;
        Assert.Equal(OrderResult.InsufficientFuel, failedRotate.Result);
        Assert.Equal(-Math.PI / 2, rotationFuelBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Direction);

        var reverseFireBattle = new Battle(new BattleConfig
        {
            Width = 5,
            Height = 5,
            RocketAmmoCost = 1,
            RuleConfigs = new Dictionary<string, string>
            {
                ["Fire"] = """["Commands.FireRocket", "Commands.ConsumeRocket"]"""
            },
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 0, Rockets: 1),
                new ShipSpawn(20, 2, new(4, 4), Math.PI, Fuel: 0, Rockets: 0)
            ]
        });

        reverseFireBattle.Submit(BattleOrder.Fire(1, 10));
        reverseFireBattle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(reverseFireBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Single(reverseFireBattle.GetSnapshot().Rockets);
        Assert.Equal(0, reverseFireBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Rockets);

        var atomicFail = reverseFireBattle.ProcessNextCommand()!.Value;
        Assert.Equal(OrderResult.InsufficientRockets, atomicFail.Result);
        Assert.Single(reverseFireBattle.GetSnapshot().Rockets);
        Assert.Equal(0, reverseFireBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Rockets);

        var recordedCollisions = new List<int[]>();
        var customCollisionBattle = new Battle(new BattleConfig
        {
            Width = 5,
            Height = 5,
            ShipCollisionRuleKey = "Collisions.Ship.RecordOnly",
            CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
            {
                ["Collisions.Ship.RecordOnly"] = colliding => new ActionCommand(() =>
                    recordedCollisions.Add(colliding.Select(s => s.Id).OrderBy(id => id).ToArray()))
            },
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 2), 0d, Fuel: 0),
                new ShipSpawn(20, 2, new(3, 2), Math.PI, Fuel: 0)
            ]
        });

        customCollisionBattle.Submit(BattleOrder.Move(1, 10));
        customCollisionBattle.Submit(BattleOrder.Move(2, 20));
        Assert.True(customCollisionBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.True(customCollisionBattle.ProcessNextCommand()!.Value.Succeeded);
        customCollisionBattle.AdvanceStep();

        Assert.Equal([10, 20], Assert.Single(recordedCollisions));
        Assert.All(customCollisionBattle.GetSnapshot().Ships, ship => Assert.True(ship.IsActive));
    }

    [Fact]
    public void RejectsInvalidJsonForFireAndCollisionRules()
    {
        Assert.Throws<FormatException>(() => new Battle(new BattleConfig
        {
            RocketAmmoCost = null,
            RuleConfigs = new Dictionary<string, string>
            {
                ["Fire"] = """["Commands.ConsumeRocket", "Commands.FireRocket"]"""
            }
        }));

        Assert.Throws<FormatException>(() => new Battle(new BattleConfig
        {
            RuleConfigs = new Dictionary<string, string>
            {
                ["Collisions.Ship"] = "[]"
            }
        }));

        Assert.Throws<FormatException>(() => new Battle(new BattleConfig
        {
            ShipCollisionRuleKey = "Collisions.Ship.Unknown"
        }));
    }
}
