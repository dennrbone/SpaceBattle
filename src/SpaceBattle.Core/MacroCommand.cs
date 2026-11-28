namespace SpaceBattle.Core;

internal sealed class MacroCommand(GameItem item, params ICommand[] commands) : ICommand
{
    public void Execute()
    {
        var snapshot = item.Capture();

        try
        {
            foreach (var command in commands)
                command.Execute();
        }
        catch
        {
            item.Restore(snapshot);
            throw;
        }
    }
}
