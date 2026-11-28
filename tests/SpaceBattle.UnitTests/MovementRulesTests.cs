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
                Assert.Same(ship.Item, args[0]);
                Assert.Equal(1, ship.Fuel);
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
