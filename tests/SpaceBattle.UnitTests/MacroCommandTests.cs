using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class MacroCommandTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoresPositionAndFuelAfterAPartialChange(bool rejectsMovement)
    {
        var ship = new Ship(1, new(1, 2), new(1, 1), 5);
        Exception failure = rejectsMovement
            ? new OutsideBattlefieldException()
            : new InvalidOperationException("The second command failed.");
        ICommand macro = new MacroCommand(ship.Item,
            new StubCommand(() =>
            {
                ship.Position = new Vector2D(2, 3);
                ship.Fuel = 3;
            }),
            new StubCommand(() =>
            {
                Assert.Equal((new Vector2D(2, 3), 3), (ship.Position, ship.Fuel));
                throw failure;
            }),
            new StubCommand(() => throw new InvalidOperationException("A later command was executed.")));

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
        ICommand macro = new MacroCommand(item,
            new StubCommand(() =>
            {
                item.SetValue("Direction", 2.0d);
                item.SetValue("TemporaryMarker", "created-during-macro");
            }),
            new StubCommand(() =>
            {
                Assert.Equal(2.0d, item.GetValue("Direction"));
                Assert.Equal("created-during-macro", item.GetValue("TemporaryMarker"));
                throw failure;
            }),
            new StubCommand(() => throw new InvalidOperationException("A later command was executed.")));

        Assert.Same(failure, Record.Exception(macro.Execute));

        Assert.Equal(0.5d, item.GetValue("Direction"));
        Assert.Throws<KeyNotFoundException>(() => item.GetValue("TemporaryMarker"));
    }

    private sealed class StubCommand(Action execute) : ICommand
    {
        public void Execute() => execute();
    }
}
