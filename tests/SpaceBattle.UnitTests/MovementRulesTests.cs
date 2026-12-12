using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class MovementRulesTests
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
}
