namespace SpaceBattle.Core;

internal sealed class MacroCommand(Ship ship, params ICommand[] commands) : ICommand
{
    public void Execute()
    {
        var position = ship.Position;
        var fuel = ship.Fuel;

        try
        {
            foreach (var command in commands)
                command.Execute();
        }
        catch
        {
            (ship.Position, ship.Fuel) = (position, fuel);
            throw;
        }
    }
}
