using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class MovementRulesTests
{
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
}
