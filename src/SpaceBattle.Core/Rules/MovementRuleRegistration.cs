namespace SpaceBattle.Core;

internal sealed partial class BattleScope
{
    private void ConfigureMovement(int? movementFuelCost, string? movementJson)
    {
        if (movementJson is not null)
            throw new NotSupportedException("JSON movement rules are introduced with the generator.");

        Register("Movement.HasFuelCost", (_, _) => movementFuelCost.HasValue);
    }

    private static void RegisterMovementDependencies(BattleScope scope)
    {
        scope.Register("Movement", (active, args) => active.GetOrCreateCommand(
            (IGameItem)args[0], "Movement", () => new MacroCommand((IGameItem)args[0], item =>
            {
                var move = new Move(new MovingObject(item), active.Resolve<Battlefield>("Battlefield"));
                if (!active.Resolve<bool>("Movement.HasFuelCost"))
                    return [move];

                var cost = active.Resolve<int>("Movement.FuelCost");
                return [new CheckFuel(item, cost), new BurnFuel(item, cost), move];
            })));
    }

    private sealed class MovingObject(IGameItem item) : IMovingObject
    {
        public Vector2D Position
        {
            get => (Vector2D)item.GetValue(nameof(Position));
            set => item.SetValue(nameof(Position), value);
        }

        public Vector2D Velocity => VelocityStrategy.Calculate(item);
    }
}
