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

[GenerateAdapter]
public interface IFuelTank
{
    int Fuel { get; set; }
}

internal readonly record struct MovementFuelCost(int Amount);

internal readonly record struct FuelTransferRequest(int Amount);

internal readonly record struct FuelTransferLimit(int MaxAmount);

[GenerateCommand]
internal sealed class Move(IMovingObject target) : ICommand
{
    public void Execute()
    {
        var position = target.Position;
        var velocity = target.Velocity;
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
internal sealed class CheckFuel(IFuelTank target, MovementFuelCost cost) : ICommand
{
    public void Execute()
    {
        if (target.Fuel < cost.Amount)
            throw new InsufficientFuelException();
    }
}

[GenerateCommand]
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
internal sealed class TransferFuel(
    IFuelTank receiver,
    IFuelTank tanker,
    FuelTransferRequest request,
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

internal abstract class OrderRejectedException(OrderResult reason, string message) : Exception(message)
{
    public OrderResult Reason { get; } = reason;
}

internal sealed class InsufficientFuelException()
    : OrderRejectedException(OrderResult.InsufficientFuel, "The ship has insufficient fuel.");

internal sealed class OutsideBattlefieldException()
    : OrderRejectedException(OrderResult.OutsideBattlefield, "The destination is outside the battlefield.");
