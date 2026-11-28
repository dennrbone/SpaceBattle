namespace SpaceBattle.Core;

[GenerateAdapter]
public interface IRotatableObject
{
    double Direction { get; set; }
}

internal readonly record struct RotationStep(double Radians);

[GenerateCommand]
internal sealed class RotateClockwise(IRotatableObject target, RotationStep step) : ICommand
{
    public void Execute() => target.Direction -= step.Radians;
}

[GenerateCommand]
internal sealed class RotateCounterClockwise(IRotatableObject target, RotationStep step) : ICommand
{
    public void Execute() => target.Direction += step.Radians;
}

[GenerateAdapter]
public interface IArmedObject
{
    int PlayerId { get; }
    Vector2D Position { get; }
    double Direction { get; }
}

internal sealed class RocketLauncher(Func<int, Vector2D, double, Rocket> spawn)
{
    public Rocket Launch(int ownerPlayerId, Vector2D position, double direction) =>
        spawn(ownerPlayerId, position, direction);
}

[GenerateCommand]
internal sealed class FireRocket(IArmedObject shooter, RocketLauncher launcher) : ICommand
{
    public void Execute() => launcher.Launch(shooter.PlayerId, shooter.Position, shooter.Direction);
}

internal sealed class ConsumeRocket(IGameItem item, int cost) : ICommand
{
    public void Execute()
    {
        var rockets = (int)item.GetValue(nameof(Ship.Rockets));
        if (rockets < cost)
            throw new InsufficientRocketsException();

        item.SetValue(nameof(Ship.Rockets), rockets - cost);
    }
}

internal sealed class TransferFuel(IGameItem receiver, IGameItem tanker, int requestedAmount, int maxTransfer) : ICommand
{
    public void Execute()
    {
        if (requestedAmount <= 0)
            throw new InvalidRefuelAmountException();

        var tankerFuel = (int)tanker.GetValue(nameof(Ship.Fuel));
        if (tankerFuel <= 0)
            throw new InsufficientFuelException();

        var transferred = Math.Min(Math.Min(requestedAmount, maxTransfer), tankerFuel);
        var receiverFuel = (int)receiver.GetValue(nameof(Ship.Fuel));
        tanker.SetValue(nameof(Ship.Fuel), tankerFuel - transferred);
        receiver.SetValue(nameof(Ship.Fuel), receiverFuel + transferred);
    }
}

internal sealed class InsufficientRocketsException() : Exception("The ship has no rockets remaining.");

internal sealed class InvalidRefuelAmountException() : Exception("The fuel transfer amount must be positive.");
