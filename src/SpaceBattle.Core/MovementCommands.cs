using SpaceBattle.Core;

[assembly: Dependency(typeof(IMovingObject), nameof(IMovingObject.Velocity), typeof(VelocityStrategy))]

namespace SpaceBattle.Core;

internal readonly record struct MovementFuelCost(int Amount);

public readonly record struct FuelTransferRequest(int Amount);

internal readonly record struct FuelTransferLimit(int MaxAmount);

[GenerateCommand]
[CompatibleRule("Movement")]
[CompatibleRule("StraightMove")]
internal sealed class Move(IMovingObject target) : ICommand
{
    public void Execute()
    {
        var velocity = target.Velocity;
        if (velocity == default)
            throw new ShipNotMovingException();

        var position = target.Position;
        Vector2D destination;
        try
        {
            destination = new Vector2D(checked(position.X + velocity.X), checked(position.Y + velocity.Y));
        }
        catch (OverflowException)
        {
            throw new OutsideBattlefieldException();
        }

        target.Position = destination;
    }
}

[GenerateCommand]
[CompatibleRule("Movement")]
[CompatibleRule("RotateClockwise")]
[CompatibleRule("RotateCounterClockwise")]
[CompatibleRule("Refuel")]
internal sealed class CheckFuel(IFuelTank target, MovementFuelCost cost) : ICommand
{
    public void Execute()
    {
        if (target.Fuel < cost.Amount)
            throw new InsufficientFuelException();
    }
}

[GenerateCommand]
[CompatibleRule("Movement")]
[CompatibleRule("RotateClockwise")]
[CompatibleRule("RotateCounterClockwise")]
internal sealed class BurnFuel(IFuelTank target, MovementFuelCost cost) : ICommand
{
    public void Execute()
    {
        var fuel = target.Fuel;
        if (fuel < cost.Amount)
            throw new InsufficientFuelException();

        target.Fuel = fuel - cost.Amount;
    }
}

[GenerateCommand]
[CompatibleRule("Refuel")]
internal sealed class TransferFuel(
    IFuelTank receiver,
    IFuelTank tanker,
    [CommandParameter] FuelTransferRequest request,
    FuelTransferLimit limit) : ICommand
{
    public void Execute()
    {
        if (request.Amount <= 0)
            throw new InvalidRefuelAmountException();

        var available = tanker.Fuel;
        if (available <= 0)
            throw new InsufficientFuelException();

        var transferred = Math.Min(Math.Min(request.Amount, limit.MaxAmount), available);
        tanker.Fuel = available - transferred;
        receiver.Fuel += transferred;
    }
}

public class OrderRejectedException(OrderResult reason, string message) : Exception(message)
{
    public OrderResult Reason { get; } = reason;
}

internal sealed class InsufficientFuelException()
    : OrderRejectedException(OrderResult.InsufficientFuel, "The ship has insufficient fuel.");

internal sealed class OutsideBattlefieldException()
    : OrderRejectedException(OrderResult.OutsideBattlefield, "The destination is outside the battlefield.");

internal sealed class ShipNotMovingException()
    : OrderRejectedException(OrderResult.ShipNotMoving, "The ship is not moving.");
