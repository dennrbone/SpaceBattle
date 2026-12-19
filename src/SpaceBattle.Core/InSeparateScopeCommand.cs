namespace SpaceBattle.Core;

public sealed class InSeparateScopeCommand(BattleScope scope, ICommand command) : ICommand
{
    public void Execute()
    {
        var previous = BattleScope.Current;
        try
        {
            BattleScope.Current = scope;
            command.Execute();
        }
        finally
        {
            BattleScope.Current = previous;
        }
    }
}
