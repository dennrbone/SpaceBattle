using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class MovementRulesTests
{
    private const string FuelBeforeMove = """["Commands.CheckFuel", "Commands.BurnFuel", "Commands.Move"]""";
    private const string MoveBeforeFuel = """["Commands.Move", "Commands.CheckFuel", "Commands.BurnFuel"]""";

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
    [InlineData("""["Commands.Move", "Commands.Move"]""", "exactly one")]
    [InlineData("""["Commands.Move", "Commands.CheckFuel"]""", "requires a fuel cost")]
    [InlineData("""["Commands.Move", "Commands.BurnFuel"]""", "requires a fuel cost")]
    public void RejectsInvalidRulesAtBattleCreation(string json, string reason)
    {
        var error = Assert.Throws<FormatException>(() => new Battle(5, 5, movementJson: json));

        Assert.Contains(reason, error.Message);
    }
}
