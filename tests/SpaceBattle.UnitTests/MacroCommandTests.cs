using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class MacroCommandTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoresPositionAndFuelAfterAPartialChange(bool rejectsMovement)
    {
        var ship = new Battle(5, 5).AddShip(10, 1, new(1, 2), new(1, 1), 5);
        Exception failure = rejectsMovement
            ? new OutsideBattlefieldException()
            : new InvalidOperationException("The second command failed.");
        ICommand macro = new MacroCommand(ship.Item, target =>
        [
            new StubCommand(() =>
            {
                target.SetValue(nameof(Ship.Position), new Vector2D(2, 3));
                target.SetValue(nameof(Ship.Fuel), 3);
            }),
            new StubCommand(() =>
            {
                Assert.Equal(new Vector2D(2, 3), target.GetValue(nameof(Ship.Position)));
                Assert.Equal(3, target.GetValue(nameof(Ship.Fuel)));
                Assert.Equal((new Vector2D(1, 2), 5), (ship.Position, ship.Fuel));
                throw failure;
            }),
            new StubCommand(() => throw new InvalidOperationException("A later command was executed."))
        ]);

        Assert.Same(failure, Record.Exception(macro.Execute));

        Assert.Equal((new Vector2D(1, 2), 5), (ship.Position, ship.Fuel));
    }

    [Fact]
    public void MovesAnObjectWithoutFuelUsingASingleMoveMacro()
    {
        var scope = new BattleScope(new Battlefield(5, 5), null);
        var item = new GameItem();
        item.SetValue("Position", new Vector2D(1, 2));
        item.SetValue("Direction", 0d);
        item.SetValue("Speed", 2d);

        var movement = scope.Resolve<ICommand>("Movement", item);
        movement.Execute();

        Assert.Equal(new Vector2D(3, 2), item.GetValue("Position"));
        Assert.Throws<KeyNotFoundException>(() => item.GetValue(nameof(Ship.Fuel)));
    }

    [Fact]
    public void RestoresDirectionAndRemovesAddedPropertiesAfterFailure()
    {
        var item = new GameItem();
        item.SetValue("Direction", 0.5d);
        var failure = new InvalidOperationException("Failed after changing direction.");
        ICommand macro = new MacroCommand(item, target =>
        [
            new StubCommand(() =>
            {
                target.SetValue("Direction", 2.0d);
                target.SetValue("TemporaryMarker", "created-during-macro");
            }),
            new StubCommand(() =>
            {
                Assert.Equal(2.0d, target.GetValue("Direction"));
                Assert.Equal("created-during-macro", target.GetValue("TemporaryMarker"));
                Assert.Equal(0.5d, item.GetValue("Direction"));
                throw failure;
            }),
            new StubCommand(() => throw new InvalidOperationException("A later command was executed."))
        ]);

        Assert.Same(failure, Record.Exception(macro.Execute));

        Assert.Equal(0.5d, item.GetValue("Direction"));
        Assert.Throws<KeyNotFoundException>(() => item.GetValue("TemporaryMarker"));
    }

    [Fact]
    public void MovesAlternativeGameItemWithoutFuelThroughMovementResolution()
    {
        var scope = new BattleScope(new Battlefield(6, 6), null);
        var item = new CustomGameItem(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Position"] = new Vector2D(1, 2),
            ["Direction"] = 0d,
            ["Speed"] = 2d
        });

        var movement = scope.Resolve<ICommand>("Movement", item);
        movement.Execute();

        Assert.Equal(new Vector2D(3, 2), item.GetValue("Position"));
        Assert.Throws<KeyNotFoundException>(() => item.GetValue(nameof(Ship.Fuel)));

        var nextMovement = scope.Resolve<ICommand>("Movement", item);
        Assert.NotSame(movement, nextMovement);

        item.SetValue("Direction", Math.PI / 2);
        item.SetValue("Speed", 1d);
        nextMovement.Execute();

        Assert.Equal(new Vector2D(3, 3), item.GetValue("Position"));
    }

    [Fact]
    public void RollsBackPositionChangeOnAlternativeGameItemThroughMovementResolution()
    {
        var scope = new BattleScope(
            new Battlefield(5, 5),
            movementFuelCost: 2,
            movementJson: """["Commands.Move", "Commands.CheckFuel", "Commands.BurnFuel"]""");
        var item = new CustomGameItem(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Position"] = new Vector2D(1, 1),
            ["Direction"] = 0d,
            ["Speed"] = 1d,
            ["Fuel"] = 1
        });

        var movement = scope.Resolve<ICommand>("Movement", item);
        Assert.Throws<InsufficientFuelException>(movement.Execute);

        Assert.Equal(new Vector2D(1, 1), item.GetValue("Position"));
        Assert.Equal(1, item.GetValue(nameof(Ship.Fuel)));
        Assert.Equal(0, item.WriteCount);
    }

    [Fact]
    public void RollsBackFuelAndAddedPropertyOnAlternativeGameItemThroughMovementResolution()
    {
        var scope = new BattleScope(
            new Battlefield(4, 4),
            movementFuelCost: 2,
            movementJson: """["Commands.CheckFuel", "Commands.BurnFuel", "Commands.Move"]""");
        var item = new CustomGameItem(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Position"] = new Vector2D(3, 3),
            ["Direction"] = 0d,
            ["Speed"] = 0d,
            ["Fuel"] = 3
        });

        scope.Resolve<ICommand>("Ioc.Register", "IMovingObject.Velocity",
            (BattleScope.Factory)((_, args) =>
            {
                var current = (IGameItem)args[0];
                Assert.Equal(1, current.GetValue(nameof(Ship.Fuel)));
                current.SetValue("TemporaryTag", "pending");
                Assert.Equal("pending", current.GetValue("TemporaryTag"));
                return new Vector2D(1, 0);
            })).Execute();

        var movement = scope.Resolve<ICommand>("Movement", item);
        Assert.Throws<OutsideBattlefieldException>(movement.Execute);

        Assert.Equal(new Vector2D(3, 3), item.GetValue("Position"));
        Assert.Equal(3, item.GetValue(nameof(Ship.Fuel)));
        Assert.Throws<KeyNotFoundException>(() => item.GetValue("TemporaryTag"));
        Assert.Equal(0, item.WriteCount);
    }

    private sealed class CustomGameItem(Dictionary<string, object> values) : IGameItem
    {
        public int WriteCount { get; private set; }

        public object GetValue(string key) => values[key];

        public void SetValue(string key, object value)
        {
            WriteCount++;
            values[key] = value;
        }
    }

    private sealed class StubCommand(Action execute) : ICommand
    {
        public void Execute() => execute();
    }
}
