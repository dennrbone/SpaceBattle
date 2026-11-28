namespace SpaceBattle.Core;

internal sealed class ActionCommand(Action execute) : ICommand
{
    public void Execute() => execute();
}
