namespace SpaceBattle.Core;

internal interface IMovingObject
{
    Vector2D Position { get; set; }
    Vector2D Velocity { get; }
}

internal sealed class Move(IMovingObject target, Battlefield field) : ICommand
{
    public void Execute()
    {
        var position = target.Position;
        var velocity = target.Velocity;
        var x = (long)position.X + velocity.X;
        var y = (long)position.Y + velocity.Y;
        if (!field.Contains(x, y))
            throw new OutsideBattlefieldException();

        target.Position = new Vector2D((int)x, (int)y);
    }
}

internal sealed class CheckFuel(Ship ship, int cost) : ICommand
{
    public void Execute()
    {
        if (ship.Fuel < cost)
            throw new InsufficientFuelException();
    }
}

internal sealed class BurnFuel(Ship ship, int cost) : ICommand
{
    public void Execute() => ship.Fuel -= cost;
}

internal sealed class InsufficientFuelException() : Exception("The ship has insufficient fuel.")
{
}

internal sealed class OutsideBattlefieldException() : Exception("The destination is outside the battlefield.")
{
}
