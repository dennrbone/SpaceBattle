using SpaceBattle.Core;

[assembly: Dependency(typeof(IMovingObject), nameof(IMovingObject.Velocity), typeof(VelocityStrategy))]

namespace SpaceBattle.Core;

[GenerateAdapter]
public interface IMovingObject
{
    Vector2D Position { get; set; }

    [Computed]
    Vector2D Velocity { get; }
}

public interface IMovingObjectAdapterFactory
{
    IMovingObject Create(IGameItem item);
}

[GenerateCommand]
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

internal sealed class CheckFuel(IGameItem item, int cost) : ICommand
{
    public void Execute()
    {
        if ((int)item.GetValue(nameof(Ship.Fuel)) < cost)
            throw new InsufficientFuelException();
    }
}

internal sealed class BurnFuel(IGameItem item, int cost) : ICommand
{
    public void Execute()
    {
        var fuel = (int)item.GetValue(nameof(Ship.Fuel));
        if (fuel < cost)
            throw new InsufficientFuelException();

        item.SetValue(nameof(Ship.Fuel), fuel - cost);
    }
}

internal sealed class InsufficientFuelException() : Exception("The ship has insufficient fuel.")
{
}

internal sealed class OutsideBattlefieldException() : Exception("The destination is outside the battlefield.")
{
}
