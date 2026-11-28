namespace SpaceBattle.Core;

internal sealed class BattleScope
{
    private readonly Dictionary<string, Func<Ship, ICommand>> commands = new(StringComparer.Ordinal);

    public BattleScope(Battlefield field, int? movementFuelCost)
    {
        if (movementFuelCost is int cost)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(cost, nameof(movementFuelCost));
            commands.Add("Movement", ship => new MacroCommand(ship,
                new CheckFuel(ship, cost), new BurnFuel(ship, cost), new Move(ship, field)));
        }
        else
        {
            commands.Add("Movement", ship => new Move(ship, field));
        }
    }

    public ICommand Resolve(string key, Ship ship) => commands[key](ship);
}
