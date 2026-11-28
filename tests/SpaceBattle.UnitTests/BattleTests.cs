using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class BattleTests
{
    [Fact]
    public void ProcessesOneOrderAtATimeInSubmissionOrder()
    {
        var battle = new Battle(5, 5);
        var firstShip = battle.AddShip(10, 1, new(0, 0), new(4, 4), 7);
        var secondShip = battle.AddShip(20, 2, new(4, 0), new(-2, 1), 6);
        var firstOrder = new MovementOrder(1, 10);
        var secondOrder = new MovementOrder(2, 20);

        battle.Submit(firstOrder);
        battle.Submit(secondOrder);
        Assert.Equal(new Vector2D(-2, 1), secondShip.Velocity);
        Assert.Equal(new Vector2D(0, 0), firstShip.Position);
        Assert.Equal(new Vector2D(4, 0), secondShip.Position);

        Assert.Equal((firstOrder, OrderResult.Executed), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(4, 4), 7), (firstShip.Position, firstShip.Fuel));
        Assert.Equal(new Vector2D(4, 0), secondShip.Position);

        Assert.Equal((secondOrder, OrderResult.Executed), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(2, 1), 6), (secondShip.Position, secondShip.Fuel));

        Assert.Null(battle.ProcessNextOrder());
        Assert.Equal(new Vector2D(4, 4), firstShip.Position);
        Assert.Equal(new Vector2D(2, 1), secondShip.Position);
    }

    [Fact]
    public void EmptyQueueLeavesShipInPlace()
    {
        var battle = new Battle(5, 5, movementFuelCost: 2);
        var ship = battle.AddShip(10, 1, new(1, 1), new(1, 1), 3);

        Assert.Null(battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 1), 3), (ship.Position, ship.Fuel));
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    public void BattlesResolveTheSameMovementKeyWithSeparateFuelRules(int? firstCost, int secondCost)
    {
        var first = new Battle(5, 5, firstCost);
        var second = new Battle(5, 5, secondCost);
        var firstFuel = firstCost ?? 0;
        var firstShip = first.AddShip(10, 1, new(1, 1), new(-1, -1), firstFuel);
        var secondShip = second.AddShip(10, 1, new(1, 1), new(1, 2), 3);
        var order = new MovementOrder(1, 10);

        first.Submit(order);
        second.Submit(order);

        Assert.Equal((order, OrderResult.Executed), second.ProcessNextOrder());
        Assert.Equal((new Vector2D(2, 3), 1), (secondShip.Position, secondShip.Fuel));
        Assert.Equal((new Vector2D(1, 1), firstFuel), (firstShip.Position, firstShip.Fuel));

        Assert.Equal((order, OrderResult.Executed), first.ProcessNextOrder());
        Assert.Equal((new Vector2D(0, 0), 0), (firstShip.Position, firstShip.Fuel));
    }

    [Fact]
    public void ScopeRequiresARegisteredCommandKey()
    {
        var scope = new BattleScope(new Battlefield(5, 5), null);
        var ship = new Ship(1, new(1, 1), new(1, 0), 3);

        Assert.IsType<MacroCommand>(scope.Resolve<ICommand>("Movement", ship.Item));
        Assert.Throws<KeyNotFoundException>(() => scope.Resolve<ICommand>("movement", ship.Item));
    }

    [Fact]
    public void MoveAddsVelocityToThePositionOfAMovingObject()
    {
        var target = new MovingObject(new(1, 2), new(2, -1));
        ICommand move = new Move(target, new Battlefield(5, 5));

        move.Execute();

        Assert.Equal(new Vector2D(3, 1), target.Position);
    }

    [Fact]
    public void RejectsAnOrderForAnotherPlayersShipAndContinuesTheQueue()
    {
        var battle = new Battle(5, 5, movementFuelCost: 2);
        var ship = battle.AddShip(10, 1, new(1, 1), new(1, 0), 3);
        var foreignOrder = new MovementOrder(2, 10);
        var ownOrder = new MovementOrder(1, 10);

        battle.Submit(foreignOrder);
        battle.Submit(ownOrder);

        Assert.Equal((foreignOrder, OrderResult.ShipNotOwnedByPlayer), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 1), 3), (ship.Position, ship.Fuel));
        Assert.Equal((ownOrder, OrderResult.Executed), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(2, 1), 1), (ship.Position, ship.Fuel));
    }

    [Fact]
    public void RejectsAnOrderForAnUnknownShip()
    {
        var battle = new Battle(5, 5);
        var ship = battle.AddShip(10, 1, new(1, 1), new(1, 1), 2);
        var order = new MovementOrder(1, 20);

        battle.Submit(order);

        Assert.Equal((order, OrderResult.ShipNotFound), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 1), 2), (ship.Position, ship.Fuel));
    }

    [Fact]
    public void RejectsMovementWithInsufficientFuel()
    {
        var battle = new Battle(5, 5, movementFuelCost: 2);
        var ship = battle.AddShip(10, 1, new(1, 1), new(1, 1), 1);
        var order = new MovementOrder(1, 10);

        battle.Submit(order);

        Assert.Equal((order, OrderResult.InsufficientFuel), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 1), 1), (ship.Position, ship.Fuel));
    }

    [Theory]
    [InlineData(-2, 0, 2)]
    [InlineData(3, 0, 2)]
    [InlineData(0, -2, 2)]
    [InlineData(0, 3, 2)]
    [InlineData(int.MaxValue, 0, 2)]
    [InlineData(3, 0, null)]
    public void RejectsMovementOutsideTheFieldAndPreservesPositionAndFuel(int dx, int dy, int? fuelCost)
    {
        var battle = new Battle(4, 4, fuelCost);
        var ship = battle.AddShip(10, 1, new(1, 1), new(dx, dy), 3);
        var order = new MovementOrder(1, 10);

        battle.Submit(order);

        Assert.Equal((order, OrderResult.OutsideBattlefield), battle.ProcessNextOrder());
        Assert.Equal((new Vector2D(1, 1), 3), (ship.Position, ship.Fuel));
        Assert.Null(battle.ProcessNextOrder());
    }

    [Theory]
    [InlineData(0, 5, null, "width")]
    [InlineData(5, -1, null, "height")]
    [InlineData(5, 5, -1, "movementFuelCost")]
    public void RejectsInvalidBattleConfiguration(int width, int height, int? fuelCost, string parameter)
    {
        Assert.Throws<ArgumentOutOfRangeException>(parameter, () => new Battle(width, height, fuelCost));
    }

    [Theory]
    [InlineData(-1, 1, 0, "position")]
    [InlineData(1, 1, -1, "fuel")]
    public void RejectsInvalidInitialShipState(int x, int y, int fuel, string parameter)
    {
        var battle = new Battle(5, 5);

        Assert.Throws<ArgumentOutOfRangeException>(parameter,
            () => battle.AddShip(10, 1, new(x, y), new(1, 1), fuel));
    }

    private sealed class MovingObject(Vector2D position, Vector2D velocity) : IMovingObject
    {
        public Vector2D Position { get; set; } = position;
        public Vector2D Velocity { get; } = velocity;
    }
}
