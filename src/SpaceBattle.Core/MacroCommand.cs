namespace SpaceBattle.Core;

internal sealed class MacroCommand(IGameItem item, params ICommand[] commands) : ICommand
{
    public void Execute()
    {
        var position = item.GetValue(nameof(IMovingObject.Position));
        var fuel = item.GetValue(nameof(Ship.Fuel));

        try
        {
            foreach (var command in commands)
                command.Execute();
        }
        catch
        {
            item.SetValue(nameof(IMovingObject.Position), position);
            item.SetValue(nameof(Ship.Fuel), fuel);
            throw;
        }
    }
}
