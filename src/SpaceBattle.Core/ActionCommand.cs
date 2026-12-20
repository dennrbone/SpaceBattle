namespace SpaceBattle.Core;

public sealed class ActionCommand(Action execute) : ICommand
{
    public void Execute() => execute();
}
