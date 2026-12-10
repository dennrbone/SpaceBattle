using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class MovementRulesTests
{
    private const string FuelBeforeMove = """["Commands.CheckFuel", "Commands.BurnFuel", "Commands.Move"]""";
    private const string MoveBeforeFuel = """["Commands.Move", "Commands.CheckFuel", "Commands.BurnFuel"]""";

    [Theory]
    [InlineData(null, null, 3, OrderResult.ShipNotMoving)]
    [InlineData(2, FuelBeforeMove, 3, OrderResult.ShipNotMoving)]
    [InlineData(2, FuelBeforeMove, 1, OrderResult.InsufficientFuel)]
    [InlineData(2, MoveBeforeFuel, 1, OrderResult.ShipNotMoving)]
    public void StoppedShipPreservesPositionAndFuelAndReturnsTheFirstRejection(
        int? fuelCost, string? json, int fuel, OrderResult expected)
    {
        var battle = new Battle(5, 5, fuelCost, json);
        var start = new Vector2D(1, 1);
        var ship = battle.AddShip(10, 1, start, new(0, 0), fuel);
        var order = new MovementOrder(1, 10);
        battle.Submit(order);

        Assert.Equal((order, expected), battle.ProcessNextOrder());
        Assert.Equal((start, fuel), (ship.Position, ship.Fuel));
    }

    [Fact]
    public void BattlesInTheSameProcessExecuteTheirJsonOrder()
    {
        var first = new Battle(4, 4, 2, FuelBeforeMove);
        var second = new Battle(4, 4, 2, MoveBeforeFuel);
        var start = new Vector2D(3, 3);
        var firstShip = first.AddShip(10, 1, start, new(1, 0), 1);
        var secondShip = second.AddShip(10, 1, start, new(1, 0), 1);
        var order = new MovementOrder(1, 10);
        first.Submit(order);
        second.Submit(order);

        Assert.Equal((order, OrderResult.OutsideBattlefield), second.ProcessNextOrder());
        Assert.Equal((order, OrderResult.InsufficientFuel), first.ProcessNextOrder());
        Assert.Equal((start, 1), (firstShip.Position, firstShip.Fuel));
        Assert.Equal((start, 1), (secondShip.Position, secondShip.Fuel));
    }

    [Fact]
    public void GeneratedMoveObservesFuelAlreadyBurnedAndTheMacroRestoresIt()
    {
        var scope = new BattleScope(new Battlefield(4, 4), 2, FuelBeforeMove);
        var ship = new Ship(1, new(3, 3), new(0, 0), 3);
        var strategy = scope.Resolve<ICommand>("Ioc.Register", "IMovingObject.Velocity",
            (BattleScope.Factory)((_, args) =>
            {
                var current = (IGameItem)args[0];
                Assert.Equal(1, current.GetValue(nameof(Ship.Fuel)));
                Assert.Equal(3, ship.Fuel);
                return new Vector2D(1, 0);
            }));
        strategy.Execute();

        var movement = scope.Resolve<ICommand>("Movement", ship.Item);
        Assert.Throws<OutsideBattlefieldException>(movement.Execute);
        Assert.Equal((new Vector2D(3, 3), 3), (ship.Position, ship.Fuel));
    }

    [Fact]
    public void MoveBeforeFuelCheckIsRolledBackWhenFuelIsInsufficient()
    {
        var battle = new Battle(4, 4, 2, MoveBeforeFuel);
        var ship = battle.AddShip(10, 1, new(1, 1), new(1, 0), 1);
        var order = new MovementOrder(1, 10);
        battle.Submit(order);

        Assert.Equal((order, OrderResult.InsufficientFuel), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 1), 1), (ship.Position, ship.Fuel));
    }

    [Fact]
    public void BurnFuelOnItsOwnRejectsAnInsufficientBalance()
    {
        var battle = new Battle(4, 4, 2, """["Commands.BurnFuel", "Commands.Move"]""");
        var ship = battle.AddShip(10, 1, new(1, 1), new(1, 0), 1);
        var order = new MovementOrder(1, 10);
        battle.Submit(order);

        Assert.Equal((order, OrderResult.InsufficientFuel), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 1), 1), (ship.Position, ship.Fuel));
    }

    [Fact]
    public void GeneratedAdapterUsesTheNamedPositionDependenciesAndLiveVelocityStrategy()
    {
        var scope = new BattleScope(new Battlefield(5, 5), null);
        var item = new GameItem();
        item.SetValue("Position", new Vector2D(1, 2));
        item.SetValue("Direction", Math.PI / 2);
        item.SetValue("Speed", 2d);
        var adapter = scope.Resolve<IMovingObjectAdapterFactory>("IMovingObject.AdapterFactory").Create(item);

        Assert.Equal(new Vector2D(1, 2), scope.Resolve<Vector2D>("IMovingObject.Position", item));
        var setPosition = scope.Resolve<ICommand>("IMovingObject.Position.Set", item, new Vector2D(3, 4));
        Assert.Equal(new Vector2D(1, 2), adapter.Position);
        setPosition.Execute();
        Assert.Equal(new Vector2D(3, 4), adapter.Position);
        adapter.Position = new Vector2D(0, 1);
        Assert.Equal(new Vector2D(0, 1), item.GetValue("Position"));

        Assert.Equal(new Vector2D(0, 2), adapter.Velocity);
        item.SetValue("Direction", Math.PI);
        item.SetValue("Speed", 3d);
        Assert.Equal(new Vector2D(-3, 0), adapter.Velocity);
        var rotatable = scope.Resolve<IRotatableObjectAdapterFactory>("IRotatableObject.AdapterFactory").Create(item);
        Assert.Equal(Math.PI, rotatable.Direction);
    }

    [Fact]
    public void GeneralMacroFactoryLooksUpTheProvidedRuleName()
    {
        var scope = new BattleScope(new Battlefield(5, 5), null);
        var ship = new Ship(1, new(1, 1), new(1, 0), 0);
        var registration = scope.Resolve<ICommand>("Ioc.Register", "Advance.config",
            (BattleScope.Factory)((_, _) => new[] { "Commands.Move" }));

        Assert.Throws<KeyNotFoundException>(() => scope.Resolve<ICommand>("MacroCommand", ship.Item, "Advance"));
        registration.Execute();
        scope.Resolve<ICommand>("MacroCommand", ship.Item, "Advance").Execute();

        Assert.Equal(new Vector2D(2, 1), ship.Position);
    }

    [Fact]
    public void ReusesCommandAndAdapterForSameObjectAndRuleWhileReadingLiveState()
    {
        var scope = new BattleScope(new Battlefield(6, 6), 2);
        var ship = new Ship(1, new(1, 1), new(1, 0), 5);
        var adapterCreations = 0;

        var defaultFactory = scope.Resolve<IMovingObjectAdapterFactory>("IMovingObject.AdapterFactory");
        scope.Register("IMovingObject.AdapterFactory", (_, _) =>
            new CountingMovingObjectAdapterFactory(defaultFactory, () => adapterCreations++));

        var first = scope.Resolve<ICommand>("Movement", ship.Item);
        first.Execute();
        Assert.Equal((new Vector2D(2, 1), 3), (ship.Position, ship.Fuel));

        ship.Item.SetValue("Speed", 0d);
        var stopped = scope.Resolve<ICommand>("Movement", ship.Item);
        Assert.Same(first, stopped);
        Assert.Equal(OrderResult.ShipNotMoving, Assert.Throws<ShipNotMovingException>(stopped.Execute).Reason);
        Assert.Equal((new Vector2D(2, 1), 3), (ship.Position, ship.Fuel));

        ship.Item.SetValue("Direction", Math.PI / 2);
        ship.Item.SetValue("Speed", 2d);
        var second = scope.Resolve<ICommand>("Movement", ship.Item);
        Assert.Same(first, second);
        second.Execute();
        Assert.Equal((new Vector2D(2, 3), 1), (ship.Position, ship.Fuel));

        var third = scope.Resolve<ICommand>("Movement", ship.Item);
        Assert.Same(first, third);
        Assert.Throws<InsufficientFuelException>(third.Execute);
        Assert.Equal((new Vector2D(2, 3), 1), (ship.Position, ship.Fuel));
        Assert.Equal(1, adapterCreations);

        var otherShip = new Ship(2, new(0, 0), new(1, 0), 4);
        var otherShipCommand = scope.Resolve<ICommand>("Movement", otherShip.Item);
        Assert.NotSame(first, otherShipCommand);
        Assert.Equal(2, adapterCreations);

        scope.Register("Advance.config", (_, _) => new[] { "Commands.Move" });
        var advanceCommand = scope.Resolve<ICommand>("MacroCommand", ship.Item, "Advance");
        Assert.NotSame(first, advanceCommand);
        advanceCommand.Execute();
        Assert.Equal((new Vector2D(2, 5), 1), (ship.Position, ship.Fuel));

        var otherScope = new BattleScope(new Battlefield(6, 6), null);
        var otherBattleCommand = otherScope.Resolve<ICommand>("Movement", ship.Item);
        Assert.NotSame(first, otherBattleCommand);
        Assert.Throws<OutsideBattlefieldException>(otherBattleCommand.Execute);
        Assert.Equal((new Vector2D(2, 5), 1), (ship.Position, ship.Fuel));
    }

    [Fact]
    public void RepeatedBattleOrdersReadCurrentStateAndIsolateShipsAndBattles()
    {
        var fueledBattle = new Battle(5, 5, movementFuelCost: 2);
        var freeBattle = new Battle(5, 5, movementFuelCost: null);

        var firstShip = fueledBattle.AddShip(10, 1, new(0, 0), new(1, 0), 5);
        var secondShip = fueledBattle.AddShip(20, 2, new(4, 4), new(0, -1), 2);
        var freeShip = freeBattle.AddShip(10, 1, new(0, 0), new(1, 0), 0);

        var firstOrder = new MovementOrder(1, 10);
        var secondOrder = new MovementOrder(2, 20);

        fueledBattle.Submit(firstOrder);
        fueledBattle.Submit(secondOrder);
        fueledBattle.Submit(firstOrder);
        fueledBattle.Submit(firstOrder);
        freeBattle.Submit(firstOrder);
        freeBattle.Submit(firstOrder);

        Assert.Equal((firstOrder, OrderResult.Executed), fueledBattle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 0), 3), (firstShip.Position, firstShip.Fuel));

        Assert.Equal((secondOrder, OrderResult.Executed), fueledBattle.ProcessNextOrder());
        Assert.Equal((new Vector2D(4, 3), 0), (secondShip.Position, secondShip.Fuel));

        firstShip.Item.SetValue("Direction", Math.PI / 2);
        firstShip.Item.SetValue("Speed", 2d);
        Assert.Equal((firstOrder, OrderResult.Executed), fueledBattle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 2), 1), (firstShip.Position, firstShip.Fuel));

        Assert.Equal((firstOrder, OrderResult.InsufficientFuel), fueledBattle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 2), 1), (firstShip.Position, firstShip.Fuel));

        Assert.Equal((firstOrder, OrderResult.Executed), freeBattle.ProcessNextOrder());
        Assert.Equal((firstOrder, OrderResult.Executed), freeBattle.ProcessNextOrder());
        Assert.Equal((new Vector2D(2, 0), 0), (freeShip.Position, freeShip.Fuel));
    }

    private sealed class CountingMovingObjectAdapterFactory(IMovingObjectAdapterFactory inner, Action onCreate)
        : IMovingObjectAdapterFactory
    {
        public IMovingObject Create(IGameItem item)
        {
            onCreate();
            return inner.Create(item);
        }
    }

    [Theory]
    [InlineData("[", "JSON array")]
    [InlineData("null", "exactly one")]
    [InlineData("[]", "exactly one")]
    [InlineData("[null]", "unknown operation 'null'")]
    [InlineData("""["Commands.Move", "Commands.Unknown"]""", "unknown operation 'Commands.Unknown'")]
    [InlineData("""["Ioc.Register", "Commands.Move"]""", "unknown operation 'Ioc.Register'")]
    [InlineData("""["Commands.Move", "Commands.RotateClockwise"]""", "does not allow operation 'Commands.RotateClockwise'")]
    [InlineData("""["Commands.FireRocket", "Commands.Move"]""", "does not allow operation 'Commands.FireRocket'")]
    [InlineData("""["Commands.Move", "Commands.Move"]""", "exactly one")]
    [InlineData("""["Commands.Move", "Commands.CheckFuel"]""", "requires a fuel cost")]
    [InlineData("""["Commands.Move", "Commands.BurnFuel"]""", "requires a fuel cost")]
    public void RejectsInvalidRulesAtBattleCreation(string json, string reason)
    {
        var error = Assert.Throws<FormatException>(() => new Battle(5, 5, movementJson: json));

        Assert.StartsWith("Movement ", error.Message);
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void ReplacesBoundaryStrategyInScopeWithoutModifyingMove()
    {
        var scope = new BattleScope(new Battlefield(4, 4), null);
        scope.Register("IMovingObject.Position.Set", (_, args) => new ActionCommand(() =>
        {
            var raw = (Vector2D)args[1];
            var wrapped = new Vector2D(((raw.X % 4) + 4) % 4, ((raw.Y % 4) + 4) % 4);
            ((IGameItem)args[0]).SetValue(nameof(IMovingObject.Position), wrapped);
        }));

        var item = new GameItem();
        item.SetValue("Position", new Vector2D(3, 1));
        item.SetValue("Direction", 0d);
        item.SetValue("Speed", 2d);

        scope.Resolve<ICommand>("Movement", item).Execute();

        Assert.Equal(new Vector2D(1, 1), item.GetValue("Position"));
    }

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
