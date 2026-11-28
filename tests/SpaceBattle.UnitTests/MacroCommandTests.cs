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

    private sealed class StubCommand(Action execute) : ICommand
    {
        public void Execute() => execute();
    }
}
